#!/usr/bin/env python3
"""LOCAL ONLY: tries to play other people's channels and to see provider stream addresses as non-admins.

Same environment as gate3_test.py, with the plugin installed. Saves the Gate 3 plugin configuration first.
Each attempt is reported as refused or not, and every response is searched for provider addresses.
"""

import json
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

import gate3_test as g

n = g.n
MARKERS = ("fakestreams", "/tuners/", "?ch=", "LiveStreamFiles")
FIELDS = "Path,MediaSources,MediaStreams,Overview,Tags"


def send(method, path, auth=None, body=None, headers=None, limit=2_000_000):
    h = {"Content-Type": "application/json", **(headers or {})}
    if auth:
        h["Authorization"] = auth
    req = urllib.request.Request(n.BASE + path, method=method, headers=h, data=json.dumps(body).encode() if body is not None else None)
    try:
        with urllib.request.urlopen(req, timeout=25) as r:
            return r.status, r.read(limit)
    except urllib.error.HTTPError as e:
        return e.code, e.read(limit)
    except Exception as e:  # noqa: BLE001
        return type(e).__name__, b""


def leaks(data):
    return [m for m in MARKERS if m.encode() in data]


def refused(name, resp):
    st, data = resp
    g.check(f"refused: {name}", st in (400, 401, 403, 404) and not leaks(data), f"HTTP {st} {leaks(data) or ''}")


def main():
    admin = n.Api(n.load_api_key(), "probe-admin")
    aid = n.admin_user_id(admin)
    g.fresh_guide(admin, aid, "probe")
    g.check("config saved", admin.post(f"/Plugins/{g.PLUGIN_ID}/Configuration", g.CONFIG)[0] == 204)
    expected = n.expected_channels()
    g.check("channels tagged", g.wait_for(lambda: g.tags_match(admin, aid, expected)))
    g.check("self-check Healthy", g.wait_for(lambda: admin.get("/LiveTvAccess/Status", refresh="true")[1].get("State") == "Healthy"))
    news, movies = g.channel(expected, "Test News", "tuner1"), g.channel(expected, "Test Movies", "tuner2")
    A, a, _ = n.login("A", "probe-A")
    B, b, _ = n.login("B", "probe-B")
    C, c, _ = n.login("C", "probe-C")

    print("== control: what the server holds (admin key)")
    st, data = send("GET", f"/Items?userId={aid}&ids={news}&fields={FIELDS}", admin.auth)
    items = json.loads(data).get("Items", []) if st == 200 else []
    print(f"  [INFO] admin sees channel Path={items[0].get('Path') if items else None!r}; addresses anywhere in the reply: {leaks(data)}")
    st, data = send("POST", f"/Items/{news}/PlaybackInfo?userId={aid}", admin.auth, {"UserId": aid})
    g.check("control: the admin reply does contain a provider address", st == 200 and bool(leaks(data)), f"HTTP {st} {leaks(data)}")
    st, progs = admin.get("/LiveTv/Programs", userId=aid, channelIds=news, isAiring="true", limit=1)
    prog = progs["Items"][0]["Id"]
    st, progs2 = admin.get("/LiveTv/Programs", userId=aid, channelIds=movies, isAiring="true", limit=1)
    prog2 = progs2["Items"][0]["Id"]
    ms2 = n.ok(admin.post(f"/Items/{movies}/PlaybackInfo", {"UserId": aid}, userId=aid), "pi")["MediaSources"][0]
    token2, src2 = ms2["OpenToken"], ms2["Id"]

    print("== addresses in replies (A, own channel, while playing it)")
    st, ms, ps = n.open_channel(A, a, news)
    g.check("A opens own channel", bool(ps), f"HTTP {st}")
    if ps:
        n.report_playing(A, ms, ps, news)
        g.check("open reply has no address", not leaks(json.dumps(ms).encode()))
    for path in (f"/LiveTv/Channels?userId={a}&fields={FIELDS}", f"/LiveTv/Channels/{news}?userId={a}", f"/Items/{news}?userId={a}",
                 f"/Users/{a}/Items/{news}", f"/Items?userId={a}&ids={news}&fields={FIELDS}", f"/Users/{a}/Items?ids={news}&fields={FIELDS}",
                 f"/livetv/channels/{news}?userid={a}", f"/LIVETV/CHANNELS?USERID={a}&FIELDS={FIELDS}",
                 f"/LiveTv/Programs?userId={a}&channelIds={news}&fields={FIELDS}&limit=20", f"/LiveTv/Programs/{prog}?userId={a}",
                 f"/LiveTv/Programs/Recommended?userId={a}&isAiring=true&fields={FIELDS}", f"/Items/{prog}?userId={a}",
                 f"/LiveTv/Recordings?userId={a}&fields={FIELDS}", f"/Items/Latest?userId={a}&fields={FIELDS}",
                 f"/UserItems/Resume?userId={a}&fields={FIELDS}", f"/Search/Hints?userId={a}&searchTerm=Test",
                 f"/Items?userId={a}&recursive=true&searchTerm=Test&fields={FIELDS}", f"/Items/{news}/Similar?userId={a}&fields={FIELDS}",
                 f"/Items/{news}/Ancestors?userId={a}", "/Sessions", "/System/Configuration/livetv", "/System/Configuration/LIVETV",
                 "/LiveTv/Info", "/System/Configuration"):
        st, data = send("GET", path, A.auth)
        g.check(f"no address: GET {path.split('?')[0].replace(news, '{own}').replace(prog, '{program}').replace(a, '{A}')}", not leaks(data), f"HTTP {st} {leaks(data) or ''}")
    if ps:
        g.stop(A, ms, ps, news)
        time.sleep(1)

    print("== playing someone else's channel (A -> tuner 2, C -> anything)")
    q = f"mediaSourceId={src2}&videoCodec=h264&audioCodec=aac&segmentContainer=ts"
    for who, api, uid in (("A", A, a), ("C", C, c)):
        refused(f"{who} PlaybackInfo", send("POST", f"/Items/{movies}/PlaybackInfo?userId={uid}", api.auth, {"UserId": uid, "AutoOpenLiveStream": True}))
        refused(f"{who} PlaybackInfo as another user", send("POST", f"/Items/{movies}/PlaybackInfo?userId={b}", api.auth, {"UserId": b, "AutoOpenLiveStream": True}))
        refused(f"{who} open token, own item named", send("POST", "/LiveStreams/Open", api.auth, {"OpenToken": token2, "UserId": uid, "ItemId": news}))
        for tail in (f"stream.ts?{q}", f"stream?static=true&{q}", f"master.m3u8?{q}", f"main.m3u8?{q}", f"live.m3u8?{q}"):
            refused(f"{who} /Videos/(other)/{tail.split('?')[0]}", send("GET", f"/Videos/{movies}/{tail}", api.auth, limit=4096))
        refused(f"{who} lower-case route", send("GET", f"/videos/{movies}/STREAM.ts?{q}", api.auth, limit=4096))
        refused(f"{who} /Audio/(other)/universal", send("GET", f"/Audio/{movies}/universal?userId={uid}&container=ts", api.auth, limit=4096))
        refused(f"{who} program of other channel", send("POST", f"/Items/{prog2}/PlaybackInfo?userId={uid}", api.auth, {"UserId": uid}))
        refused(f"{who} /Items/(other)/Download", send("GET", f"/Items/{movies}/Download", api.auth, limit=4096))
        refused(f"{who} /Items/(other)", send("GET", f"/Items/{movies}?userId={uid}", api.auth))
        refused(f"{who} livetv settings write with JSON body", send("POST", "/System/Configuration/livetv", api.auth, {"Params": ";" * 22 + token2, "PlaySessionId": "x"}))

    print("== joining B's open stream")
    st, msb, psb = n.open_channel(B, b, movies)
    g.check("B opens own channel", bool(psb), f"HTTP {st}")
    if psb:
        lid = msb["LiveStreamId"]
        enc = urllib.parse.quote(lid)
        params = urllib.parse.quote(";" * 22 + lid)
        for name, path in (("liveStreamId", f"/Videos/{news}/stream.ts?liveStreamId={enc}"), ("params", f"/Videos/{news}/stream.ts?params={params}"),
                           ("params, other case", f"/Videos/{news}/stream.ts?PARAMS={params}"), ("playSessionId", f"/Videos/{news}/master.m3u8?playSessionId={psb}&mediaSourceId={msb['Id']}")):
            refused(f"A via {name}", send("GET", path, A.auth, limit=4096))
            refused(f"A via {name} in a JSON body", send("GET", path.split("?")[0] + f"?mediaSourceId={msb['Id']}", A.auth,
                                                          {"liveStreamId": lid, "params": ";" * 22 + lid, "playSessionId": psb}, limit=4096))
            refused(f"nobody signed in, via {name}", send("GET", path, limit=4096))
        g.check("B's stream is unaffected", send("GET", f"/LiveTv/Channels/{movies}?userId={b}", B.auth)[0] == 200)
        g.stop(B, msb, psb, movies)

    print("== not signed in, or with made-up credentials")
    fake = n.CLIENT.format(dev="fake") + ', Token="0123456789abcdef0123456789abcdef"'
    claims = {"Jellyfin-UserId": b, "Jellyfin-IsApiKey": "true", "X-Forwarded-For": "127.0.0.1"}
    for label, auth, headers in (("no token", None, None), ("made-up token", fake, None), ("claim headers", None, claims),
                                 ("made-up X-Emby-Token", None, {"X-Emby-Token": "0123456789abcdef0123456789abcdef"})):
        for tail in (f"stream.ts?{q}", f"master.m3u8?{q}", f"stream.ts?{q}&api_key=made-up"):
            refused(f"{label}: {tail.split('?')[0]}{' +api_key' if 'api_key' in tail else ''}", send("GET", f"/Videos/{movies}/{tail}", auth, headers=headers, limit=4096))

    failed = [r for r in g.results if not r[1]]
    print(f"\n{len(g.results) - len(failed)}/{len(g.results)} checks passed")
    for name, _, detail in failed:
        print(f"  FAILED {name} ({detail})")
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
