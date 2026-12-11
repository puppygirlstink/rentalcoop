using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace RentalCoop
{
    /// <summary>A copy of Umi's model that follows another player's position and animation.</summary>
    public class RemoteAvatar
    {
        public GameObject Root;
        public float Height = 1f;
        Animator anim;
        bool hasSpeed, hasReversed;
        bool first = true;

        public bool Alive { get { return Root != null; } }

        public static RemoteAvatar Create(RemotePlayer p, PlayerController local)
        {
            var model = local.transform.Find("Model");
            if (model == null) return null;

            var a = new RemoteAvatar();
            a.Root = new GameObject("CoopPlayer_" + p.Id);
            a.Root.transform.SetPositionAndRotation(p.Pos, Quaternion.Euler(0f, p.RotY, 0f));
            a.Root.transform.localScale = local.transform.lossyScale;

            var clone = UnityEngine.Object.Instantiate(model.gameObject, a.Root.transform, false);
            clone.name = "CoopModel";
            clone.transform.localPosition = model.localPosition;
            clone.transform.localRotation = model.localRotation;
            clone.transform.localScale = model.localScale;
            clone.SetActive(true);

            // The copy must be scenery only: no collisions, no game logic, and no objects that
            // dialogue commands could mistake for the real Umi (they look objects up by name).
            foreach (var c in clone.GetComponentsInChildren<Collider>(true)) UnityEngine.Object.Destroy(c);
            var gameAssembly = typeof(PlayerController).Assembly;
            foreach (var mb in clone.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (mb == null) continue;
                var type = mb.GetType();
                if (type.Assembly == gameAssembly)
                {
                    mb.gameObject.name = mb.gameObject.name + "_Coop";
                    if (!(mb is ShirtSelector)) UnityEngine.Object.Destroy(mb);
                }
                else if (type.Namespace == "UnityEngine.Animations.Rigging")
                {
                    // The head-look rig points at objects owned by the local player.
                    mb.enabled = false;
                }
            }

            a.anim = clone.GetComponentInChildren<Animator>(true);
            if (a.anim != null)
            {
                a.anim.applyRootMotion = false;
                foreach (var prm in a.anim.parameters)
                {
                    if (prm.name == "speed") a.hasSpeed = true;
                    if (prm.name == "isreversed") a.hasReversed = true;
                }
            }

            float top = a.Root.transform.position.y;
            foreach (var rend in clone.GetComponentsInChildren<Renderer>(true))
                top = Mathf.Max(top, rend.bounds.max.y);
            a.Height = Mathf.Clamp(top - a.Root.transform.position.y, 0.2f, 5f);

            if (!string.IsNullOrEmpty(p.Face)) a.ApplyFace(p.Face);
            return a;
        }

        public void Tick(RemotePlayer p, float dt)
        {
            if (Root == null) return;
            if (Root.activeSelf != p.Visible) Root.SetActive(p.Visible);
            var tr = Root.transform;
            var rot = Quaternion.Euler(0f, p.RotY, 0f);
            if (first || (tr.position - p.Pos).sqrMagnitude > 9f)
            {
                tr.SetPositionAndRotation(p.Pos, rot);
                first = false;
            }
            else
            {
                float k = 1f - Mathf.Exp(-14f * dt);
                tr.position = Vector3.Lerp(tr.position, p.Pos, k);
                tr.rotation = Quaternion.Slerp(tr.rotation, rot, k);
            }
            if (anim != null && p.Visible)
            {
                if (hasSpeed) anim.SetFloat("speed", p.Speed);
                if (hasReversed) anim.SetBool("isreversed", p.Reversed);
            }
        }

        /// <summary>Mirror the other player's facial expression (the game swaps Umi's face material by id).</summary>
        public void ApplyFace(string materialId)
        {
            try
            {
                if (Root == null || PlayerController.Instance == null) return;
                var changer = PlayerController.Instance.GetComponentInChildren<ChangeUmiMaterial>(true);
                if (changer == null) return;
                var mats = Traverse.Create(changer).Field("materials").GetValue<Dictionary<string, Material>>();
                var src = Traverse.Create(changer).Field("skinnedMeshRenderer").GetValue<SkinnedMeshRenderer>();
                Material face;
                if (mats == null || src == null || !mats.TryGetValue(materialId, out face)) return;
                foreach (var smr in Root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                {
                    if (smr.sharedMesh != src.sharedMesh) continue;
                    var arr = smr.materials;
                    if (arr.Length == 0) continue;
                    arr[0] = face;
                    smr.materials = arr;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log("ApplyFace: " + ex.Message);
            }
        }

        public void Destroy()
        {
            if (Root != null) UnityEngine.Object.Destroy(Root);
            Root = null;
        }
    }

    public static class PlayerSync
    {
        const float SendInterval = 1f / 20f;
        static float nextSend;
        static PlayerController cachedFor;
        static Animator localAnim;
        static Transform localModel;
        static bool animHasSpeed, animHasReversed;
        public static string LocalFace;
        /// <summary>Avatars are copies of the local Umi; rebuild them when her outfit changes.</summary>
        public static int RebuildAtFrame = -1;

        static void Cache(PlayerController pc)
        {
            if (cachedFor == pc) return;
            cachedFor = pc;
            localAnim = null;
            localModel = null;
            animHasSpeed = animHasReversed = false;
            LocalFace = null;
            if (pc == null) return;
            localModel = pc.transform.Find("Model");
            localAnim = pc.GetComponentInChildren<Animator>(true);
            if (localAnim != null)
            {
                foreach (var prm in localAnim.parameters)
                {
                    if (prm.name == "speed") animHasSpeed = true;
                    if (prm.name == "isreversed") animHasReversed = true;
                }
            }
        }

        public static void Update(Session s)
        {
            if (!s.Ready) return;
            var pc = PlayerController.Instance;
            if (pc == null) pc = null; // collapse Unity's destroyed-object "null" to a real null
            Cache(pc);
            int scene = SceneManager.GetActiveScene().buildIndex;

            if (Time.unscaledTime >= nextSend)
            {
                nextSend = Time.unscaledTime + SendInterval;
                bool hasBody = pc != null;
                bool visible = hasBody && (localModel == null || localModel.gameObject.activeInHierarchy);
                Vector3 pos = hasBody ? pc.transform.position : Vector3.zero;
                float rotY = hasBody ? pc.transform.eulerAngles.y : 0f;
                float speed = 0f;
                bool reversed = false;
                if (hasBody && localAnim != null && localAnim.isActiveAndEnabled)
                {
                    if (animHasSpeed) speed = localAnim.GetFloat("speed");
                    if (animHasReversed) reversed = localAnim.GetBool("isreversed");
                }
                s.Send(Msg.PlayerState, w =>
                {
                    w.Write(scene);
                    w.Write(hasBody);
                    w.Write(visible);
                    w.Write(pos.x); w.Write(pos.y); w.Write(pos.z);
                    w.Write(rotY);
                    w.Write(speed);
                    w.Write(reversed);
                }, false);
            }

            float dt = Time.unscaledDeltaTime;
            bool rebuild = RebuildAtFrame >= 0 && Time.frameCount >= RebuildAtFrame;
            if (rebuild) RebuildAtFrame = -1;
            foreach (var p in s.Players.Values)
            {
                if (rebuild && p.Avatar != null) { p.Avatar.Destroy(); p.Avatar = null; }
                bool want = pc != null && p.Fresh && p.HasBody && p.Scene == scene;
                if (p.Avatar != null && (!want || !p.Avatar.Alive))
                {
                    p.Avatar.Destroy();
                    p.Avatar = null;
                }
                if (want && p.Avatar == null)
                {
                    try { p.Avatar = RemoteAvatar.Create(p, pc); }
                    catch (Exception ex) { Plugin.Log("Avatar: " + ex); }
                }
                if (p.Avatar != null) p.Avatar.Tick(p, dt);
            }
        }
    }
}
