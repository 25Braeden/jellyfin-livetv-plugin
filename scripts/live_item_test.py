#!/usr/bin/env python3
"""Live test (LOCAL ONLY): a channel plugin's live items (Sports Hub's Live Sports games) count in the one-stream limit.

Same environment as gate3_test.py, plus the Sports Hub plugin, with its fake provider's files from
jellyfin-plugin-sportscenter/dev (tuners/sports.m3u, tuners/sports.xml, test-media/live.ts). Needs two games on now.
"""

import sys
import threading
import time
import urllib.error
import urllib.parse
import urllib.request

import gate3_test as g

n = g.n
URL = "/tuners/sports.m3u"


def info(api, uid, item):
    st, r = api.post(f"/Items/{item}/PlaybackInfo", {"UserId": uid, "AutoOpenLiveStream": True}, userId=uid)
    return (st, r["MediaSources"][0], r["PlaySessionId"]) if st == 200 else (st, r, None)


class Direct(threading.Thread):
    """Plays an item's direct stream, like an app that doesn't transcode, until stopped."""

    def __init__(self, api, item, source):
        super().__init__(daemon=True)
        self.req = urllib.request.Request(f"{n.BASE}/Videos/{item}/stream?static=true&mediaSourceId={source}", headers={"Authorization": api.auth})
        self.status, self.bytes, self.halt, self.ready = None, 0, threading.Event(), threading.Event()
        self.start()
        self.ready.wait(60)

    def run(self):
        try:
            with urllib.request.urlopen(self.req, timeout=60) as r:
                self.status = r.status
                while not self.halt.is_set() and (chunk := r.read(8192)):
                    self.bytes += len(chunk)
                    self.ready.set()
        except urllib.error.HTTPError as e:
            self.status = e.code
        finally:
            self.ready.set()

    def stop(self):
        self.halt.set()
        self.join(30)


def hls(api, item, source, session):
    q = urllib.parse.urlencode({"mediaSourceId": source, "playSessionId": session, "deviceId": api.auth.split('DeviceId="')[1].split('"')[0],
                                "videoCodec": "h264", "audioCodec": "aac", "segmentContainer": "ts"})
    return g.raw_get(api, f"/Videos/{item}/live.m3u8?{q}", timeout=90)


def main():
    admin = n.Api(n.load_api_key(), "li-admin")
    aid = n.admin_user_id(admin)
    path = f"/Plugins/{g.PLUGIN_ID}/Configuration"
    A, a, _ = n.login("A", "li-A")
    A2, _, _ = n.login("A", "li-A-second-device")
    news = g.channel(n.expected_channels(), "Test Live TS", "tuner1")

    live_tv = n.ok(admin.get("/System/Configuration/livetv"), "config")
    if not any(t["Url"] == URL for t in live_tv["TunerHosts"]):
        t = n.ok(admin.post("/LiveTv/TunerHosts", {"Type": "m3u", "Url": URL, "FriendlyName": "Fake sports", "TunerCount": 0, "AllowStreamSharing": True}), "tuner")
        n.ok(admin.post("/LiveTv/ListingProviders", {"Type": "xmltv", "Path": "/tuners/sports.xml", "EnableAllTuners": False, "EnabledTuners": [t["Id"]]}, validateListings="false", validateLogin="false"), "guide")
    print("guide refresh:", n.run_task(admin, "RefreshGuide"))
    config = {**g.CONFIG, "Tuners": [*g.CONFIG["Tuners"], {"Key": "sports", "Url": URL}], "Users": [{"UserName": "A", "TunerKeys": ["tuner1", "sports"]}, {"UserName": "B", "TunerKey": "tuner2"}], "LimitUsersToOneStream": True}
    n.ok(admin.post(path, config), "save")
    g.check("Healthy with the sports tuner", g.wait_for(lambda: admin.get("/LiveTvAccess/Status", refresh="true")[1].get("State") == "Healthy"))
    policy = n.users_by_name(admin)["A"]["Policy"]
    n.ok(admin.post(f"/Users/{a}/Policy", {**policy, "EnableAllChannels": True}), "policy")

    def games(api, uid):
        libs = n.ok(api.get("/Channels", userId=uid), "channels")["Items"]
        lib = next(c["Id"] for c in libs if c["Name"] == "Live Sports")
        on = next(f["Id"] for f in n.ok(api.get(f"/Channels/{lib}/Items", userId=uid), "folders")["Items"] if f["Name"] == "On now")
        return n.ok(api.get(f"/Channels/{lib}/Items", userId=uid, folderId=on), "games")["Items"]

    g.check("A sees at least two live games", g.wait_for(lambda: len(games(A, a)) >= 2))
    one, two = games(A, a)[:2]
    print(f"  games: {one['Name']} / {two['Name']}")

    print("== direct stream")
    st, src, _ = info(A, a, one["Id"])
    g.check("A may play a game", st == 200, f"HTTP {st}")
    d = Direct(A, one["Id"], src["Id"])
    g.check("the game streams", d.status == 200 and d.bytes > 0, f"HTTP {d.status}, {d.bytes} bytes")
    r = n.open_channel(A2, a, news)
    g.check("game + Live TV channel on a second device = 409", r[0] == 409 and "already watching" in str(r[1]), f"HTTP {r[0]}: {r[1]}")
    g.check("game + another game = 409", info(A2, a, two["Id"])[0] == 409)
    d2 = Direct(A2, two["Id"], "x")
    g.check("another game's stream without asking first = 409", d2.status == 409, f"HTTP {d2.status}")
    g.check("the same game on a second device = 200", info(A2, a, one["Id"])[0] == 200)
    d.stop()
    g.check("after the game's connection closes, a Live TV channel opens", g.wait_for(lambda: g.plays(A2, a, news)[0], 20))

    print("== HLS (what web and most apps use)")
    st, src, ps = info(A, a, one["Id"])
    st, body = hls(A, one["Id"], src["Id"], ps)
    g.check("HLS playlist of a game", st == 200 and b"#EXTM3U" in body, f"HTTP {st}")
    A.post("/Sessions/Playing", {"ItemId": one["Id"], "MediaSourceId": src["Id"], "PlaySessionId": ps, "PlayMethod": "Transcode"})
    time.sleep(33)
    g.check("35 s later, still playing by the app's reports: Live TV = 409", n.open_channel(A2, a, news)[0] == 409)
    A.post("/Sessions/Playing/Stopped", {"ItemId": one["Id"], "MediaSourceId": src["Id"], "PlaySessionId": ps})
    st, ms, ps = n.open_channel(A2, a, news)
    g.check("after the stop report, a Live TV channel opens at once", st == 200, f"HTTP {st}")

    print("== the other way round")
    g.check("Live TV channel + game = 409", info(A, a, one["Id"])[0] == 409)
    d3 = Direct(A, one["Id"], src["Id"])
    g.check("Live TV channel + game's stream = 409", d3.status == 409, f"HTTP {d3.status}")
    if ps:
        g.stop(A2, ms, ps, news)
    g.check("after the channel stops, the game plays", g.wait_for(lambda: info(A, a, one["Id"])[0] == 200, 20))

    print("== admins, and limit off")
    st, src, _ = info(admin, aid, one["Id"])
    d = Direct(admin, one["Id"], src["Id"])
    st, ms, ps = n.open_channel(admin, aid, news)
    g.check("admin: game + channel at once", (d.status, st) == (200, 200), f"HTTP {d.status}/{st}")
    d.stop()
    g.stop(admin, ms, ps, news)
    n.ok(admin.post(path, {**config, "LimitUsersToOneStream": False}), "limit off")
    g.wait_for(lambda: admin.get("/LiveTvAccess/Status", refresh="true")[1].get("State") == "Healthy")
    st, src, _ = info(A, a, one["Id"])
    d = Direct(A, one["Id"], src["Id"])
    st, ms, ps = n.open_channel(A2, a, news)
    g.check("limit off: game + channel at once", (d.status, st) == (200, 200), f"HTTP {d.status}/{st}")
    d.stop()
    if ps:
        g.stop(A2, ms, ps, news)
    n.ok(admin.post(f"/Users/{a}/Policy", {**n.users_by_name(admin)["A"]["Policy"], "EnableAllChannels": policy["EnableAllChannels"]}), "policy back")
    n.ok(admin.post(path, g.CONFIG), "restore")


if __name__ == "__main__":
    main()
    failed = [r for r in g.results if not r[1]]
    print(f"{len(g.results) - len(failed)}/{len(g.results)} passed")
    sys.exit(1 if failed else 0)
