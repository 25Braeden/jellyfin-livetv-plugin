#!/usr/bin/env python3
"""Live test (LOCAL ONLY) of several tuners per user and the one-stream limit. Same environment as gate3_test.py.

With "--old-config" it only checks the access that a configuration saved by an older version gives, changing nothing.
"""

import sys
import time

import gate3_test as g

n = g.n


def main():
    admin = n.Api(n.load_api_key(), "mt-admin")
    aid = n.admin_user_id(admin)
    expected = n.expected_channels()
    t1, t2 = g.channels_by(expected, "tuner1"), g.channels_by(expected, "tuner2")
    news, live = g.channel(expected, "Test News", "tuner1"), g.channel(expected, "Test Live TS", "tuner1")
    movies = g.channel(expected, "Test Movies", "tuner2")
    A, a, _ = n.login("A", "mt-A")
    A2, _, _ = n.login("A", "mt-A-second-device")
    B, b, _ = n.login("B", "mt-B")
    path = f"/Plugins/{g.PLUGIN_ID}/Configuration"

    def healthy():
        return admin.get("/LiveTvAccess/Status", refresh="true")[1].get("State") == "Healthy"

    if "--old-config" in sys.argv:
        cfg = n.ok(admin.get(path), "config")
        g.check("loaded entries have no list yet (an old file)", all(not u.get("TunerKeys") for u in cfg["Users"]), str(len(cfg["Users"])))
        g.check("self-check Healthy", g.wait_for(healthy))
        g.check("A sees exactly tuner 1", g.visible(A, a) == (200, t1))
        g.check("B sees exactly tuner 2", g.visible(B, b) == (200, t2))
        g.check("A plays its channel", *g.plays(A, a, news))
        return

    def configure(limit):
        users = [{"UserName": "A", "TunerKeys": ["tuner1", "tuner2"]}, {"UserName": "B", "TunerKey": "tuner2"}]
        n.ok(admin.post(path, {**g.CONFIG, "Users": users, "LimitUsersToOneStream": limit}), "save")
        g.check(f"saved (limit {limit}), Healthy", g.wait_for(healthy))

    def opened(api, uid, cid):
        st, ms, ps = n.open_channel(api, uid, cid)
        return st, ms, ps

    try:
        print("== two tuners")
        configure(True)
        g.check("A sees both tuners' channels", g.wait_for(lambda: g.visible(A, a) == (200, t1 | t2)))
        g.check("B still sees exactly tuner 2", g.visible(B, b) == (200, t2))
        blocked = n.users_by_name(admin)["A"]["Policy"]["BlockedTags"]
        g.check("A's blocked tags", blocked == ["livetv-unassigned"], str(blocked))
        g.check("A plays a tuner 1 channel", *g.plays(A, a, news))
        g.check("A plays a tuner 2 channel right after", *g.plays(A, a, movies))
        g.check("B still can't open tuner 1", opened(B, b, news)[0] == 403)

        print("== limit on")
        st, ms, ps = opened(A, a, live)
        n.report_playing(A, ms, ps, live)
        g.check("A opens tuner 1", st == 200, f"HTTP {st}")
        r = opened(A2, a, movies)
        g.check("A's second device on tuner 2 = 409", r[0] == 409 and "already watching" in str(r[1]), f"HTTP {r[0]}: {r[1]}")
        st2, ms2, ps2 = opened(A2, a, live)
        g.check("A's second device on the same channel = 200", st2 == 200, f"HTTP {st2}")
        g.stop(A2, ms2, ps2, live)
        g.stop(A, ms, ps, live)
        st, ms, ps = opened(A, a, movies)
        g.check("after stopping, A opens tuner 2 at once", st == 200, f"HTTP {st}")

        print("== limit on, stream shared with B")
        stb, msb, psb = opened(B, b, movies)
        n.report_playing(B, msb, psb, movies)
        n.report_playing(A, ms, ps, movies)
        g.check("B shares A's stream", stb == 200 and msb["LiveStreamId"] == ms["LiveStreamId"], f"HTTP {stb}")
        g.check("A can't open another channel meanwhile = 409", opened(A, a, news)[0] == 409)
        n.report_playing(A, ms, ps, movies, stopped=True)
        st, ms, ps = opened(A, a, news)
        g.check("A stops while B keeps watching: A opens another channel at once", st == 200, f"HTTP {st} {'' if ps else ms}")
        if ps:
            g.stop(A, ms, ps, news)
        g.stop(B, msb, psb, movies)
        time.sleep(1)

        print("== limit off")
        configure(False)
        st, ms, ps = opened(A, a, live)
        st2, ms2, ps2 = opened(A2, a, movies)
        g.check("A opens one channel on each tuner", (st, st2) == (200, 200), f"HTTP {st}/{st2}")
        for api, m, p, c in ((A, ms, ps, live), (A2, ms2, ps2, movies)):
            if p:
                g.stop(api, m, p, c)
    finally:
        n.ok(admin.post(path, g.CONFIG), "restore")


if __name__ == "__main__":
    main()
    failed = [r for r in g.results if not r[1]]
    print(f"{len(g.results) - len(failed)}/{len(g.results)} passed")
    sys.exit(1 if failed else 0)
