using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Coop
{
    /// <summary>
    /// Stable identity for scene objects across two independent game instances.
    /// Both instances load the same mission, so the transform hierarchy is the same;
    /// we encode "name|siblingIndex" per level and resolve it on the peer.
    /// </summary>
    internal static class ItemPath
    {
        public static string Of(Transform t)
        {
            if (t == null) return string.Empty;

            var chain = new List<Transform>();
            Transform cur = t;
            while (cur != null)
            {
                chain.Add(cur);
                cur = cur.parent;
            }

            var sb = new StringBuilder();
            for (int i = chain.Count - 1; i >= 0; i--)
            {
                if (sb.Length > 0) sb.Append('/');
                sb.Append(chain[i].name);
                sb.Append('|');
                sb.Append(chain[i].GetSiblingIndex());
            }
            return sb.ToString();
        }

        /// <summary>
        /// Path of <paramref name="t"/> relative to <paramref name="root"/>, e.g.
        /// "Structure|3/WingR|10/Engine03|4". Stable for prefab instances: both
        /// instances build the same hierarchy from the same prefab, while the
        /// absolute path would contain the "(Clone)" instance index and float away
        /// with the floating origin.
        /// </summary>
        public static string Rel(Transform root, Transform t)
        {
            if (root == null || t == null) return string.Empty;

            var chain = new List<Transform>();
            Transform cur = t;
            while (cur != null && cur != root)
            {
                chain.Add(cur);
                cur = cur.parent;
            }
            if (cur != root) return string.Empty;      // not under root

            var sb = new StringBuilder();
            for (int i = chain.Count - 1; i >= 0; i--)
            {
                if (sb.Length > 0) sb.Append('/');
                sb.Append(chain[i].name);
                sb.Append('|');
                sb.Append(chain[i].GetSiblingIndex());
            }
            return sb.ToString();
        }

        /// <summary>Inverse of <see cref="Rel"/>.</summary>
        public static Transform ResolveRel(Transform root, string rel)
        {
            if (root == null) return null;
            if (string.IsNullOrEmpty(rel)) return root;

            string[] parts = rel.Split('/');
            Transform cur = root;
            for (int p = 0; p < parts.Length; p++)
            {
                string name;
                int index;
                SplitSegment(parts[p], out name, out index);

                Transform next = null;
                if (index >= 0 && index < cur.childCount && cur.GetChild(index).name == name)
                    next = cur.GetChild(index);

                if (next == null)
                {
                    for (int c = 0; c < cur.childCount; c++)
                    {
                        if (cur.GetChild(c).name == name) { next = cur.GetChild(c); break; }
                    }
                }
                if (next == null) return null;
                cur = next;
            }
            return cur;
        }

        public static Transform Resolve(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;

            Transform direct = ResolveInActiveScene(path);
            if (direct != null) return direct;

            // Fallback: UI roots often live in DontDestroyOnLoad, which the active
            // scene does not list. Build a one-shot index over every loaded object
            // and look the path up there.
            return ResolveViaIndex(path);
        }

        private static Transform ResolveInActiveScene(string path)
        {
            string[] parts = path.Split('/');
            if (parts.Length == 0) return null;

            string name;
            int index;
            SplitSegment(parts[0], out name, out index);

            Transform cur = null;
            GameObject[] roots;
            try { roots = SceneManager.GetActiveScene().GetRootGameObjects(); }
            catch { return null; }

            // Root level: prefer exact name + index, fall back to name only.
            for (int i = 0; i < roots.Length; i++)
            {
                if (roots[i] != null && roots[i].name == name && roots[i].transform.GetSiblingIndex() == index)
                {
                    cur = roots[i].transform;
                    break;
                }
            }
            if (cur == null)
            {
                for (int i = 0; i < roots.Length; i++)
                {
                    if (roots[i] != null && roots[i].name == name)
                    {
                        cur = roots[i].transform;
                        break;
                    }
                }
            }
            if (cur == null) return null;

            for (int p = 1; p < parts.Length; p++)
            {
                SplitSegment(parts[p], out name, out index);

                Transform next = null;
                if (index >= 0 && index < cur.childCount && cur.GetChild(index).name == name)
                    next = cur.GetChild(index);

                if (next == null)
                {
                    for (int c = 0; c < cur.childCount; c++)
                    {
                        if (cur.GetChild(c).name == name) { next = cur.GetChild(c); break; }
                    }
                }

                if (next == null) return null;
                cur = next;
            }
            return cur;
        }

        private static Dictionary<string, Transform> _index;
        private static string _indexScene = "\x00";
        private static int _indexFrame = -1;

        private static Transform ResolveViaIndex(string path)
        {
            string scene = "";
            try { scene = SceneManager.GetActiveScene().name; } catch { }

            if (_index == null || scene != _indexScene || Time.frameCount - _indexFrame > 300)
            {
                _indexScene = scene;
                _indexFrame = Time.frameCount;
                _index = new Dictionary<string, Transform>();

                try
                {
                    Transform[] all = Resources.FindObjectsOfTypeAll<Transform>();
                    for (int i = 0; i < all.Length; i++)
                    {
                        Transform t = all[i];
                        if (t == null || t.parent != null) continue;

                        // Skip prefab assets (they are not part of the running scene).
                        bool inScene = true;
                        try { inScene = t.gameObject.scene.IsValid(); } catch { }
                        if (!inScene) continue;

                        Walk(t, 0);
                    }
                }
                catch { }
            }

            Transform hit;
            return _index != null && _index.TryGetValue(path, out hit) ? hit : null;
        }

        private static void Walk(Transform t, int depth)
        {
            if (t == null || _index == null || depth > 64 || _index.Count > 80000) return;

            try
            {
                string p = Of(t);
                if (!_index.ContainsKey(p)) _index[p] = t;
            }
            catch { }

            int n = 0;
            try { n = t.childCount; } catch { return; }
            for (int i = 0; i < n; i++) Walk(t.GetChild(i), depth + 1);
        }

        private static void SplitSegment(string seg, out string name, out int index)
        {
            int bar = seg.LastIndexOf('|');
            if (bar <= 0)
            {
                name = seg;
                index = -1;
                return;
            }
            name = seg.Substring(0, bar);
            int parsed;
            index = int.TryParse(seg.Substring(bar + 1), out parsed) ? parsed : -1;
        }
    }
}
