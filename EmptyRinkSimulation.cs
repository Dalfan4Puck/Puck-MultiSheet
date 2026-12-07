using System.Collections.Generic;
using UnityEngine;

namespace PHLPracticeModPack
{
    /// <summary>
    /// Cloned sheets stay in the physics scene even when nobody is on them. That cost
    /// is paid every server tick and is what still hitches after the sync cap. A sheet
    /// with no human, no puck, and no computer goalie has its clone colliders turned
    /// off. They are turned back on before a teleport or a goalie spawn onto that sheet.
    /// Rink 1 is the level's own geometry and is never touched.
    /// </summary>
    internal static class EmptyRinkSimulation
    {
        private static readonly Dictionary<int, Collider[]> byRink = new Dictionary<int, Collider[]>();
        private static readonly HashSet<int> awake = new HashSet<int>();
        private static float nextTick;
        private static bool logged;

        internal static void Clear()
        {
            byRink.Clear();
            awake.Clear();
            nextTick = 0f;
            logged = false;
        }

        internal static void Capture(int rinkIndex, Transform root, int firstNewChild)
        {
            if (rinkIndex <= 0 || root == null) return;

            var cols = new List<Collider>();
            int childCount = root.childCount;
            for (int i = firstNewChild; i < childCount; i++)
            {
                Transform child = root.GetChild(i);
                if (child == null) continue;
                Collider[] found = child.GetComponentsInChildren<Collider>(true);
                for (int c = 0; c < found.Length; c++)
                {
                    if (found[c] != null)
                        cols.Add(found[c]);
                }
            }

            byRink[rinkIndex] = cols.ToArray();
            awake.Add(rinkIndex);
        }

        internal static void Wake(int rinkIndex)
        {
            if (rinkIndex <= 0) return;
            Set(rinkIndex, true);
        }

        internal static void TickServer()
        {
            if (byRink.Count == 0) return;
            if (Time.unscaledTime < nextTick) return;
            nextTick = Time.unscaledTime + 0.5f;

            MultiRinkConfig cfg = MultiRinkConfig.Current;
            int[] humans = RinkMotdService.CountPlayersPerRink(cfg);
            int n = humans != null ? humans.Length : 0;
            bool[] need = new bool[Mathf.Max(n, 9)];
            for (int i = 0; i < n && i < need.Length; i++)
            {
                if (humans[i] > 0)
                    need[i] = true;
            }

            try
            {
                var pucks = PuckRegistry.GetPucks(false);
                if (pucks != null && cfg != null)
                {
                    for (int i = 0; i < pucks.Count; i++)
                    {
                        Puck puck = pucks[i];
                        if (puck == null) continue;
                        int rink = RinkLocator.NearestRink(cfg, puck.transform.position);
                        if (rink >= 0 && rink < need.Length)
                            need[rink] = true;
                    }
                }
            }
            catch { }

            foreach (int rink in byRink.Keys)
            {
                bool on = rink < need.Length && need[rink];
                if (!on && ComputerGoaliesMode.IsRunningOnRink(rink))
                    on = true;
                Set(rink, on);
            }

            if (!logged)
            {
                logged = true;
                int asleep = 0;
                int colliders = 0;
                foreach (KeyValuePair<int, Collider[]> kv in byRink)
                {
                    if (!awake.Contains(kv.Key))
                        asleep++;
                    colliders += kv.Value != null ? kv.Value.Length : 0;
                }
                Debug.Log("[PHLPractice] Empty-rink physics: " + asleep + " of " + byRink.Count
                    + " cloned sheets asleep (" + colliders + " colliders tracked).");
            }
        }

        private static void Set(int rinkIndex, bool on)
        {
            if (!byRink.TryGetValue(rinkIndex, out Collider[] cols) || cols == null)
                return;
            bool was = awake.Contains(rinkIndex);
            if (was == on) return;
            if (on) awake.Add(rinkIndex);
            else awake.Remove(rinkIndex);

            for (int i = 0; i < cols.Length; i++)
            {
                Collider col = cols[i];
                if (col != null && col.enabled != on)
                    col.enabled = on;
            }
        }
    }
}
