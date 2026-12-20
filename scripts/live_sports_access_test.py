#!/usr/bin/env python3
"""LOCAL ONLY: who can play and see Sports Hub's Live Sports games, and whether a provider address ever gets out.

Same environment as live_item_test.py (both plugins, the fake sports tuner, at least one game on now). A may watch the
sports tuner, B may not, C has no Live TV. Run it once with LIVE_SPORTS_KEEP=1, take LiveTvAccess out, restart and run
it again with LIVE_SPORTS_ONLY=1: Sports Hub must hold on its own (the channel tags and blocked tags stay in Jellyfin).
"""

import json
import os
import re
import subprocess
import sys
import time

import access_probe as p
import gate3_test as g
import live_item_test as li

n = g.n
ONLY = os.environ.get("LIVE_SPORTS_ONLY") == "1"
p.MARKERS = ("fakestreams", "hunter2", "/tuners/", "?ch=", "ticket=", "SportsHub/LiveSports")
FIELDS = p.FIELDS


def docker(*args):
    r = subprocess.run(["docker", *args], capture_output=True, text=True, check=False)
    return r.stdout + r.stderr


def prepare(admin):
    live_tv = n.ok(admin.get("/System/Configuration/livetv"), "config")
    if not any(t["Url"] == li.URL for t in live_tv["TunerHosts"]):
        t = n.ok(admin.post("/LiveTv/TunerHosts", {"Type": "m3u", "Url": li.URL, "FriendlyName": "Fake sports", "TunerCount": 0, "AllowStreamSharing": True}), "tuner")
        n.ok(admin.post("/LiveTv/ListingProviders", {"Type": "xmltv", "Path": "/tuners/sports.xml", "EnableAllTuners": False, "EnabledTuners": [t["Id"]]}, validateListings="false", validateLogin="false"), "guide")
    print("guide refresh:", n.run_task(admin, "RefreshGuide"))
    if not ONLY:
        config = {**g.CONFIG, "Tuners": [*g.CONFIG["Tuners"], {"Key": "sports", "Url": li.URL}], "Users": [{"UserName": "A", "TunerKeys": ["tuner1", "sports"]}, {"UserName": "B", "TunerKey": "tuner2"}]}
        n.ok(admin.post(f"/Plugins/{g.PLUGIN_ID}/Configuration", config), "save")
        g.check("Healthy with the sports tuner", g.wait_for(lambda: admin.get("/LiveTvAccess/Status", refresh="true")[1].get("State") == "Healthy"))
    users = n.users_by_name(admin)
    for name in "ABC":
        n.ok(admin.post(f"/Users/{users[name]['Id']}/Policy", {**users[name]["Policy"], "EnableAllChannels": True}), "policy")


def main():
    admin = n.Api(n.load_api_key(), "ls-admin")
    aid = n.admin_user_id(admin)
    prepare(admin)
    (A, a, _), (A2, _, _), (B, b, _), (C, c, _) = n.login("A", "ls-A"), n.login("A", "ls-A2"), n.login("B", "ls-B"), n.login("C", "ls-C")
    lib = next(x["Id"] for x in n.ok(admin.get("/Channels", userId=aid), "channels")["Items"] if x["Name"] == "Live Sports")

    def folders(api, uid):
        st, r = api.get(f"/Channels/{lib}/Items", userId=uid)
        return {f["Name"]: f["Id"] for f in r["Items"]} if st == 200 else {}

    def games(api, uid, folder="On now"):
        f = folders(api, uid).get(folder)
        st, r = api.get(f"/Channels/{lib}/Items", userId=uid, folderId=f, fields=FIELDS) if f else (0, None)
        return r["Items"] if st == 200 else []

    g.check("A sees live games", g.wait_for(lambda: len(games(A, a)) > 0, 420))
    game = games(A, a)[0]
    gid = game["Id"]

    def exists():
        return admin.get(f"/Items/{gid}", userId=aid)[0] == 200

    print(f"  game: {game['Name']}")
    g.check("the game is there (admin)", exists())
    since = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())

    print("== not signed in, or without the sports channels")
    q = "mediaSourceId=x&videoCodec=h264&audioCodec=aac&segmentContainer=ts"
    for who, api, uid in (("nobody", None, a), ("B", B, b), ("C", C, c)):
        auth = api.auth if api else None
        for path in (f"/Videos/{gid}/stream?static=true", f"/Videos/{gid}/stream.ts?{q}", f"/videos/{gid}/STREAM?static=true", f"/Videos/{gid}/master.m3u8?{q}",
                     f"/Videos/{gid}/main.m3u8?{q}", f"/Videos/{gid}/live.m3u8?{q}", f"/Videos/{gid}/hls1/main/0.ts?{q}&runtimeTicks=0&actualSegmentLengthTicks=1",
                     f"/Audio/{gid}/stream?static=true", f"/Audio/{gid}/universal?userId={uid}&container=ts", f"/Items/{gid}/Download", f"/Items/{gid}/File",
                     f"/Items/{gid}?userId={uid}", f"/Items/{gid}/PlaybackInfo?userId={uid}"):
            p.refused(f"{who} GET {path.split('?')[0].replace(gid, '{game}')}", p.send("GET", path, auth, limit=4096))
        p.refused(f"{who} PlaybackInfo", p.send("POST", f"/Items/{gid}/PlaybackInfo?userId={uid}", auth, {"UserId": uid, "AutoOpenLiveStream": True}))
        p.refused(f"{who} PlaybackInfo as A", p.send("POST", f"/Items/{gid}/PlaybackInfo?userId={a}", auth, {"UserId": a}))
        p.refused(f"{who} LiveStreams/Open", p.send("POST", "/LiveStreams/Open", auth, {"ItemId": gid, "UserId": uid, "OpenToken": "x"}))
    for who, api, uid in (("B", B, b), ("C", C, c)):
        st, data = p.send("GET", f"/Items?userId={uid}&ids={gid}&fields={FIELDS}", api.auth)
        g.check(f"{who} can't list the game by id", gid not in data.decode(), f"HTTP {st}")
        st, data = p.send("GET", f"/Search/Hints?userId={uid}&searchTerm={game['Name'].split(' at ')[0].split()[-1]}", api.auth)
        g.check(f"{who} can't find the game by search", gid not in data.decode(), f"HTTP {st}")

    print("== one user's view doesn't change another's")
    mine = {x["Id"] for x in games(A, a)}
    g.check("B sees no games", not games(B, b))
    for folder in list(folders(admin, aid)):
        games(B, b, folder)
        games(C, c, folder)
    g.check("the game is still there after B and C opened every folder", exists())
    g.check("A may play the game it had on screen", A.post(f"/Items/{gid}/PlaybackInfo", {"UserId": a}, userId=a)[0] == 200)
    now = {x["Id"] for x in games(A, a)}
    g.check("A still sees its games", bool(now) and gid in now, f"{len(mine)} before, {len(now)} now")
    names = [x["Name"] for x in games(A, a)]
    g.check("each game once", len(names) == len(set(names)), f"{len(names)} games")
    st, page = A.get(f"/Channels/{lib}/Items", userId=a, folderId=folders(A, a)["On now"], startIndex=0, limit=1)
    g.check("a page of one has one game and the full total", st == 200 and len(page["Items"]) == 1 and page["TotalRecordCount"] == len(names), f"{page['TotalRecordCount'] if st == 200 else st}")

    print("== A plays; no reply holds an address")
    for who, api, uid in (("A", A, a), ("admin", admin, aid)):
        for method, path, body in (("POST", f"/Items/{gid}/PlaybackInfo?userId={uid}", {"UserId": uid, "AutoOpenLiveStream": True}), ("GET", f"/Items/{gid}/PlaybackInfo?userId={uid}", None),
                                   ("GET", f"/Items/{gid}?userId={uid}", None), ("GET", f"/Users/{uid}/Items/{gid}", None), ("GET", f"/Items?userId={uid}&ids={gid}&fields={FIELDS}", None),
                                   ("GET", f"/Channels/{lib}/Items?userId={uid}&fields={FIELDS}", None), ("GET", f"/Items/Latest?userId={uid}&parentId={lib}&fields={FIELDS}", None),
                                   ("GET", f"/Channels/Items/Latest?userId={uid}&fields={FIELDS}", None), ("GET", f"/UserItems/Resume?userId={uid}&fields={FIELDS}", None)):
            st, data = p.send(method, path, api.auth, body)
            g.check(f"{who}: no address in {method} {path.split('?')[0].replace(gid, '{game}').replace(uid, '{user}').replace(lib, '{library}')}", st == 200 and not p.leaks(data), f"HTTP {st} {p.leaks(data) or ''}")
    st, src, ps = li.info(A, a, gid)
    g.check("the app is told not to play the source itself", st == 200 and not src.get("SupportsDirectPlay") and not src.get("Path"), f"HTTP {st}")
    d = li.Direct(A, gid, src["Id"])
    g.check("A's direct stream plays through Jellyfin", d.status == 200 and d.bytes > 0, f"HTTP {d.status}, {d.bytes} bytes")
    d.stop()
    time.sleep(2)
    st, src, ps = li.info(A, a, gid)
    st, body = li.hls(A, gid, src["Id"], ps)
    g.check("A's HLS stream starts", st == 200 and b"#EXTM3U" in body and not p.leaks(body), f"HTTP {st} {p.leaks(body) or ''}")
    A.post("/Sessions/Playing", {"ItemId": gid, "MediaSourceId": src["Id"], "PlaySessionId": ps, "PlayMethod": "Transcode"})
    segment = next((x for x in body.decode().splitlines() if x and not x.startswith("#")), "")
    segment = segment if segment.startswith("/") else f"/Videos/{gid}/{segment}"
    st, data = p.send("GET", segment, A.auth, limit=4096)
    g.check("A gets a video segment", st == 200 and data[:1] == b"\x47", f"HTTP {st}")
    p.refused("B gets A's running segment", p.send("GET", segment, B.auth, limit=4096))
    for who, api in (("A", A), ("admin", admin)):
        st, data = p.send("GET", "/Sessions", api.auth)
        g.check(f"{who}: no address in GET /Sessions while playing", st == 200 and not p.leaks(data), f"HTTP {st} {p.leaks(data) or ''}")

    print("== the internal link and the logs")
    logs = docker("logs", "--since", since, n.JELLYFIN_CONTAINER)
    g.check("no provider address in Jellyfin's log", "hunter2" not in logs and "fakestreams" not in logs)
    link = next(iter(re.findall(r"(/SportsHub/LiveSports/stream\?ticket=[\w.-]+)", logs)), None)
    g.check("Jellyfin plays the internal link (seen in its own log)", link)
    if link:
        def inside(*headers):
            h = [x for v in headers for x in ("-H", v)]
            return docker("exec", n.JELLYFIN_CONTAINER, "curl", "-s", "-o", "/dev/null", "-w", "%{http_code} %{redirect_url}", *h, "http://127.0.0.1:8096" + link)

        g.check("the link works from inside the server", inside().startswith("302 http://fakestreams/") and "hunter2" in inside())
        g.check("not through a proxy on the server", inside("X-Forwarded-For: 203.0.113.9").startswith("404"), inside("X-Forwarded-For: 203.0.113.9"))
        p.refused("the link from outside", p.send("GET", link, A.auth))
        p.refused("the link from outside, pretending to be local", p.send("GET", link, None, headers={"X-Forwarded-For": "127.0.0.1"}))
        g.check("a changed link is refused inside too", "404" in docker("exec", n.JELLYFIN_CONTAINER, "curl", "-s", "-o", "/dev/null", "-w", "%{http_code}", "http://127.0.0.1:8096" + link[:-4] + "AAAA"))
    A.post("/Sessions/Playing/Stopped", {"ItemId": gid, "MediaSourceId": src["Id"], "PlaySessionId": ps})
    A.call("DELETE", "/Videos/ActiveEncodings", query={"deviceId": "ls-A", "playSessionId": ps})

    if not ONLY and os.environ.get("LIVE_SPORTS_KEEP") != "1":
        n.ok(admin.post(f"/Plugins/{g.PLUGIN_ID}/Configuration", g.CONFIG), "restore")


if __name__ == "__main__":
    main()
    failed = [r for r in g.results if not r[1]]
    print(f"{len(g.results) - len(failed)}/{len(g.results)} passed")
    sys.exit(1 if failed else 0)
