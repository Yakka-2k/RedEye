using System.Collections.Generic;
using System.Linq;
using GameNetcodeStuff;
using UnityEngine;
using UnityEngine.UI;

namespace RedEye
{
    public class RedEyeController
    {
        private bool _active;
        private bool _initialized;

        private GameObject _overlayRoot;
        private RawImage _screenTint;
        private RawImage _scanline;

        // Shared HDRP/Lit additive material for Hygrodere mesh overlay.
        // Only created if a Hygrodere is present.
        private Material _overlayMat;

        // Per-renderer tracking.
        // Standard enemies: material copy swap (original working approach).
        // Hygrodere Icosphere: additive mesh overlay (our renderer, untouchable by game).
        private class TrackedRenderer
        {
            public Renderer  Original;
            public Material[] OriginalMaterials; // non-null = copy path
            public Material[] CopiedMaterials;
            public Renderer  Overlay;            // non-null = overlay path
            public MaterialPropertyBlock OverlayBlock;
        }

        private readonly Dictionary<Renderer, TrackedRenderer> _tracked
            = new Dictionary<Renderer, TrackedRenderer>();

        private float _refreshTimer;
        private const float REFRESH_INTERVAL = 0.5f;

        // Cached per-frame references - avoids repeated component lookups
        private Camera _cachedCam;
        private PlayerControllerB _cachedPlayer;

        // Pre-allocated raycast buffer - avoids per-frame heap allocation from SphereCastAll
        private readonly RaycastHit[] _raycastBuffer = new RaycastHit[32];

        // Cache for bracket renderer lookups (target transform → renderer bounds center)
        private readonly Dictionary<Transform, Renderer> _bracketRendCache
            = new Dictionary<Transform, Renderer>();

        // Hazard glow interval is longer since hazards don't move or change
        private float _hazardRefreshTimer;
        private const float HAZARD_REFRESH_INTERVAL = 3.0f;

        // Scanline tuning
        private const float SCANLINE_CYCLE   = 2.5f;
        private const float SCANLINE_HEIGHT  = 50f;
        private const float SCANLINE_OPACITY = 0.01f;

        private float _glitchUntil;
        private float _nextGlitchAt;
        private float _glitchX;
        private float _glitchOpacityMul = 1f;

        // Target HUD
        // Info panel: fixed screen position (configurable), shows name + distance.
        // World brackets: 4 corner L-shapes that follow the enemy in screen space.
        private GameObject _hudRoot;
        private RectTransform _hudCanvasRt;  // root RT used for screen→canvas conversion
        private RectTransform _hudPanelRt;
        private UnityEngine.UI.Text _hudName;
        private UnityEngine.UI.Text _hudDist;
        private RectTransform[] _bracketCorners; // TL, TR, BR, BL
        private float _hudFadeTimer;
        private const float HUD_FADE_TIME = 2.0f;

        private float _time;

        public void Toggle()
        {
            if (!_initialized) Initialize();
            SetActive(!_active);
            Plugin.Logger.LogInfo($"RedEye: Toggled to {_active}.");
            RedEyeRunner.Instance?.PlayClick();
        }

        public void Tick(float deltaTime)
        {
            if (!_active) return;
            _time += deltaTime;

            _refreshTimer -= deltaTime;
            if (_refreshTimer <= 0f)
            {
                RefreshEnemyTargets();
                _refreshTimer = REFRESH_INTERVAL;
            }

            _hazardRefreshTimer -= deltaTime;
            if (_hazardRefreshTimer <= 0f)
            {
                RefreshHazardTargets();
                _hazardRefreshTimer = HAZARD_REFRESH_INTERVAL;
            }

            UpdateScreenTint();
            UpdateScanline();
            UpdateTargetHUD();
        }

        // Called from LateUpdate so glow writes happen after all AI Update() calls.
        public void ApplyGlowColors()
        {
            if (!_active) return;
            UpdateGlow();
        }

        private void Initialize()
        {
            try
            {
                BuildOverlay();
                BuildTargetHUD();
                _initialized = true;
                Plugin.Logger.LogInfo("RedEye: Initialized.");
            }
            catch (System.Exception e)
            {
                Plugin.Logger.LogError($"RedEye: Init failed - {e.Message}");
            }
        }

        private void SetActive(bool value)
        {
            _active = value;
            if (_overlayRoot != null) _overlayRoot.SetActive(value);
            if (_hudRoot != null) _hudRoot.SetActive(value);
            if (!value)
            {
                ClearAll();
                _bracketRendCache.Clear();
                _cachedCam    = null;
                _cachedPlayer = null;
            }
        }

        // ── Target Collection ──────────────────────────────────────────────────

        private readonly HashSet<Renderer> _validBuffer = new HashSet<Renderer>();

        private void RefreshEnemyTargets()
        {
            _validBuffer.Clear();

            if (RoundManager.Instance != null)
                foreach (var enemy in RoundManager.Instance.SpawnedEnemies)
                {
                    if (enemy == null || enemy.isEnemyDead) continue;
                    foreach (var r in enemy.GetComponentsInChildren<Renderer>())
                        if (r != null) _validBuffer.Add(r);
                }

            // Remove stale enemy renderers (not in valid buffer AND not a hazard)
            var toRemove = _tracked.Keys
                .Where(r => r == null || (!_validBuffer.Contains(r) && !IsTrackedHazard(r)))
                .ToList();
            foreach (var r in toRemove)
            {
                if (_tracked.TryGetValue(r, out var t)) RestoreTracked(t);
                _tracked.Remove(r);
            }

            foreach (var r in _validBuffer)
                if (!_tracked.ContainsKey(r)) TrackRenderer(r);
        }

        private void RefreshHazardTargets()
        {
            if (!Plugin.IncludeHazards.Value) return;

            _validBuffer.Clear();
            CollectHazardRenderers<Turret>(_validBuffer);
            CollectHazardRenderers<Landmine>(_validBuffer);
            CollectHazardRenderers<SpikeRoofTrap>(_validBuffer);

            // Remove stale hazard renderers
            var toRemove = _tracked.Keys
                .Where(r => r == null || (IsTrackedHazard(r) && !_validBuffer.Contains(r)))
                .ToList();
            foreach (var r in toRemove)
            {
                if (_tracked.TryGetValue(r, out var t)) RestoreTracked(t);
                _tracked.Remove(r);
            }

            foreach (var r in _validBuffer)
                if (!_tracked.ContainsKey(r)) TrackRenderer(r);
        }

        // Returns true if this renderer was tracked via the hazard path
        // (checked by seeing if its root has a known hazard component)
        private static bool IsTrackedHazard(Renderer r)
        {
            if (r == null) return false;
            Transform root = r.transform.root;
            return root.GetComponentInChildren<Turret>()        != null
                || root.GetComponentInChildren<Landmine>()      != null
                || root.GetComponentInChildren<SpikeRoofTrap>() != null;
        }

        private static void CollectHazardRenderers<T>(HashSet<Renderer> bag) where T : MonoBehaviour
        {
            foreach (var obj in Object.FindObjectsOfType<T>())
            {
                if (obj == null) continue;
                // Walk to the root of the prefab hierarchy before searching for renderers.
                // The MonoBehaviour component may sit on a child object while the actual
                // mesh renderers live on siblings or parents - root traversal catches all of them.
                Transform root = obj.transform.root;
                foreach (var r in root.GetComponentsInChildren<Renderer>())
                    if (r != null) bag.Add(r);
            }
        }

        // ── Track / Restore ────────────────────────────────────────────────────

        private void TrackRenderer(Renderer rend)
        {
            // Never track our own overlay renderers or non-visual renderer types
            if (rend.gameObject.name == "RedEye_GlowOverlay") return;
            if (rend is LineRenderer || rend.GetType().Name == "VFXRenderer") return;

            // Determine which path to use based on material fingerprint.
            //
            // HDRP Lit path (material copy): material has _EmissiveColor AND at least
            // one HDRP-specific emission property (_EmissiveIntensity or _EmissiveColorLDR).
            // This covers standard HDRP enemies and most mod enemies using HDRP/Lit.
            //
            // Overlay path (mesh overlay): anything else - custom shaders, built-in shaders,
            // non-HDRP materials, and partial HDRP implementations. This includes vanilla
            // enemies like the Hygrodere, and any modded enemies using non-standard shaders.
            // Since the overlay uses our own HDRP/Lit renderer, it works regardless of
            // what shader the original enemy uses.
            bool isHDRPLit = false;
            if (rend.sharedMaterials != null)
                foreach (var m in rend.sharedMaterials)
                    if (m != null &&
                        m.HasProperty("_EmissiveColor") &&
                        (m.HasProperty("_EmissiveIntensity") || m.HasProperty("_EmissiveColorLDR")))
                    { isHDRPLit = true; break; }

            if (isHDRPLit)
            {
                var originals = rend.sharedMaterials;
                if (originals == null || originals.Length == 0) return;

                var copies = new Material[originals.Length];
                for (int i = 0; i < originals.Length; i++)
                    copies[i] = originals[i] != null ? new Material(originals[i]) : null;

                rend.sharedMaterials = copies;

                _tracked[rend] = new TrackedRenderer
                {
                    Original          = rend,
                    OriginalMaterials = originals,
                    CopiedMaterials   = copies
                };
            }
            else
            {
                // Overlay path - works for any enemy regardless of shader
                var overlayRend = BuildMeshOverlay(rend);
                if (overlayRend != null)
                {
                    _tracked[rend] = new TrackedRenderer
                    {
                        Original     = rend,
                        Overlay      = overlayRend,
                        OverlayBlock = new MaterialPropertyBlock()
                    };
                }
            }
        }

        private Renderer BuildMeshOverlay(Renderer source)
        {
            EnsureOverlayMaterial();
            if (_overlayMat == null) return null;

            var go = new GameObject("RedEye_GlowOverlay");
            go.transform.SetParent(source.transform, false);
            go.transform.localPosition = Vector3.zero;
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale    = Vector3.one;

            if (source is SkinnedMeshRenderer smr)
            {
                var o        = go.AddComponent<SkinnedMeshRenderer>();
                o.sharedMesh = smr.sharedMesh;
                o.bones      = smr.bones;
                o.rootBone   = smr.rootBone;
                o.sharedMaterial = _overlayMat;
                return o;
            }

            if (source is MeshRenderer)
            {
                var mf = source.GetComponent<MeshFilter>();
                if (mf == null) { Object.Destroy(go); return null; }
                go.AddComponent<MeshFilter>().sharedMesh = mf.sharedMesh;
                var o = go.AddComponent<MeshRenderer>();
                o.sharedMaterial = _overlayMat;
                return o;
            }

            Object.Destroy(go);
            return null;
        }

        private void EnsureOverlayMaterial()
        {
            if (_overlayMat != null) return;

            Shader shader = Shader.Find("HDRP/Lit") ?? Shader.Find("HDRP/Unlit");
            if (shader == null)
            {
                Plugin.Logger.LogError("RedEye: No suitable overlay shader found - Hygrodere will not glow.");
                return;
            }

            _overlayMat = new Material(shader) { name = "RedEye_OverlayMat", renderQueue = 3000 };
            _overlayMat.SetFloat("_SurfaceType",       1f); // Transparent
            _overlayMat.SetFloat("_BlendMode",         1f); // Additive
            _overlayMat.SetFloat("_ZWrite",            0f);
            _overlayMat.SetFloat("_AlphaCutoffEnable", 0f);
            if (_overlayMat.HasProperty("_BaseColor"))
                _overlayMat.SetColor("_BaseColor", Color.black);
            if (_overlayMat.HasProperty("_EmissiveColor"))
            {
                _overlayMat.EnableKeyword("_EMISSION");
                _overlayMat.SetColor("_EmissiveColor", Color.black);
            }
            if (_overlayMat.HasProperty("_EmissiveIntensity"))
                _overlayMat.SetFloat("_EmissiveIntensity", 1f);

            Plugin.Logger.LogInfo($"RedEye: Overlay material created ({shader.name}).");
        }

        private static void RestoreTracked(TrackedRenderer t)
        {
            if (t.Overlay != null)
            {
                if (t.Overlay.gameObject != null)
                    Object.Destroy(t.Overlay.gameObject);
            }
            else if (t.OriginalMaterials != null && t.Original != null)
            {
                t.Original.sharedMaterials = t.OriginalMaterials;
                if (t.CopiedMaterials != null)
                    foreach (var m in t.CopiedMaterials)
                        if (m != null) Object.Destroy(m);
            }
        }

        private void ClearAll()
        {
            foreach (var t in _tracked.Values) RestoreTracked(t);
            _tracked.Clear();
        }

        // ── Per-frame glow ─────────────────────────────────────────────────────

        private int _glowFrameCounter;

        private void UpdateGlow()
        {
            // Throttle emission writes to every other frame.
            // Pulse cycle is 1.5s so skipping one frame (16ms) is imperceptible.
            _glowFrameCounter++;
            if (_glowFrameCounter % 2 != 0) return;

            float pulse    = 0.7f + 0.3f * (Mathf.Sin(_time * Mathf.PI / 0.75f) * 0.5f + 0.5f);
            float flicker  = Random.Range(0.92f, 1.08f);
            float maxRange = Plugin.MaxRange.Value;
            float userMul  = Plugin.GlowIntensity.Value;
            Color baseColor = Plugin.ResolvePresetColor(Plugin.Color.Value);

            // Use cached player position - avoids repeated component lookup per renderer
            Vector3? playerPos = GetCachedPlayerPosition();

            foreach (var t in _tracked.Values)
            {
                if (t.Original == null) continue;

                float distFactor = 1.0f;
                if (playerPos.HasValue)
                {
                    float dist = Vector3.Distance(playerPos.Value, t.Original.transform.position);
                    distFactor = Mathf.Lerp(2.5f, 0.6f, Mathf.Clamp01(dist / maxRange));
                }

                float intensity = distFactor * pulse * flicker;
                Color glow = new Color(
                    baseColor.r * intensity,
                    baseColor.g * intensity,
                    baseColor.b * intensity, 1f);

                float mc = Mathf.Max(glow.r, glow.g, glow.b, 0.001f);
                Color glowN = new Color(glow.r / mc, glow.g / mc, glow.b / mc, 1f);

                if (t.Overlay != null)
                {
                    // Hygrodere overlay: drive our own HDRP/Lit renderer's emission
                    t.Overlay.GetPropertyBlock(t.OverlayBlock);
                    t.OverlayBlock.SetColor("_EmissiveColor",    glow * userMul);
                    t.OverlayBlock.SetColor("_EmissiveColorLDR", glowN);
                    t.OverlayBlock.SetFloat("_EmissiveIntensity", 500f * userMul);
                    t.OverlayBlock.SetColor("_BaseColor",        Color.black);
                    t.Overlay.SetPropertyBlock(t.OverlayBlock);
                }
                else if (t.CopiedMaterials != null)
                {
                    // Standard enemies: set emission on the material copies we own
                    foreach (var mat in t.CopiedMaterials)
                    {
                        if (mat == null) continue;
                        ApplyEmission(mat, glow, glowN, userMul);
                    }
                }
            }
        }

        private static void ApplyEmission(Material mat, Color glow, Color glowN, float userMul)
        {
            if (mat.HasProperty("_EmissionColor"))
            {
                mat.EnableKeyword("_EMISSION");
                mat.SetColor("_EmissionColor", glow);
            }
            if (mat.HasProperty("_EmissiveColor"))
                mat.SetColor("_EmissiveColor", glow * userMul);
            if (mat.HasProperty("_EmissiveColorLDR"))
                mat.SetColor("_EmissiveColorLDR", glowN);
            if (mat.HasProperty("_EmissiveIntensity"))
                mat.SetFloat("_EmissiveIntensity", 500f * userMul);

            // HDRP Lit materials can have an emissive map texture that multiplies
            // _EmissiveColor. If the map is mostly black (common on fur/skin shaders
            // for subtle detail highlights only), our emission gets zeroed out even
            // though _EmissiveColor is set. Replace it with white on our copy so
            // emission fills the whole surface uniformly.
            if (mat.HasProperty("_EmissiveColorMap"))
                mat.SetTexture("_EmissiveColorMap", Texture2D.whiteTexture);

            // Ensure the intensity mode uses the separate _EmissiveIntensity value
            // rather than embedding intensity in the color itself.
            if (mat.HasProperty("_UseEmissiveIntensity"))
                mat.SetFloat("_UseEmissiveIntensity", 1f);
        }

        private Vector3? GetCachedPlayerPosition()
        {
            if (_cachedPlayer == null)
            {
                var sor = StartOfRound.Instance;
                if (sor != null) _cachedPlayer = sor.localPlayerController;
            }
            return _cachedPlayer != null ? (Vector3?)_cachedPlayer.transform.position : null;
        }

        private Camera GetCachedCamera()
        {
            if (_cachedCam == null)
            {
                if (_cachedPlayer == null)
                {
                    var sor = StartOfRound.Instance;
                    if (sor != null) _cachedPlayer = sor.localPlayerController;
                }
                if (_cachedPlayer != null) _cachedCam = _cachedPlayer.gameplayCamera;
            }
            return _cachedCam;
        }

        private static Vector3? GetLocalPlayerPosition()
        {
            var sor = StartOfRound.Instance;
            if (sor != null && sor.localPlayerController != null)
                return sor.localPlayerController.transform.position;
            return null;
        }

        // ── Screen Tint ────────────────────────────────────────────────────────

        private void UpdateScreenTint()
        {
            if (_screenTint == null) return;
            Color tint = Plugin.ResolvePresetColor(Plugin.Color.Value);
            tint.a = Mathf.Clamp(Plugin.ScreenTintOpacity.Value, 0f, 0.2f);
            _screenTint.color = tint;
        }

        // ── CRT Scanline ───────────────────────────────────────────────────────

        private void UpdateScanline()
        {
            if (_scanline == null) return;
            if (!Plugin.EnableScanline.Value) { _scanline.gameObject.SetActive(false); return; }
            _scanline.gameObject.SetActive(true);

            if (_time >= _nextGlitchAt && _time >= _glitchUntil)
            {
                _glitchUntil      = _time + Random.Range(0.04f, 0.13f);
                _glitchX          = Random.Range(-30f, 30f);
                _glitchOpacityMul = Random.Range(0.35f, 1.7f);
                _nextGlitchAt     = _glitchUntil + Random.Range(0.4f, 1.6f);
            }
            bool glitching   = _time < _glitchUntil;
            float xOffset    = glitching ? _glitchX : 0f;
            float opacityMul = glitching ? _glitchOpacityMul : 1f;

            float t = (_time % SCANLINE_CYCLE) / SCANLINE_CYCLE;
            _scanline.rectTransform.anchoredPosition = new Vector2(xOffset, -t * (Screen.height + SCANLINE_HEIGHT));

            Color preset = Plugin.ResolvePresetColor(Plugin.Color.Value);
            _scanline.color = new Color(
                Mathf.Lerp(1f, preset.r, 0.4f),
                Mathf.Lerp(1f, preset.g, 0.4f),
                Mathf.Lerp(1f, preset.b, 0.4f),
                Mathf.Clamp01(SCANLINE_OPACITY * opacityMul));
        }

        // ── Target HUD ─────────────────────────────────────────────────────────

        // Unified targeting result - holds either an enemy or a hazard
        private struct TargetInfo
        {
            public string    DisplayName;
            public Transform Transform;
        }

        private TargetInfo? _lastTargetInfo;

        private void UpdateTargetHUD()
        {
            if (_hudRoot == null) return;

            if (!Plugin.EnableTargetHUD.Value)
            {
                _hudRoot.SetActive(false);
                return;
            }

            if (_hudPanelRt != null)
                _hudPanelRt.anchoredPosition = new Vector2(
                    Plugin.HUDPositionX.Value,
                    Plugin.HUDPositionY.Value);

            TargetInfo? target = GetLookedAtTarget();
            Color presetColor = Plugin.ResolvePresetColor(Plugin.Color.Value);

            if (target.HasValue)
            {
                _lastTargetInfo = target;
                _hudFadeTimer   = HUD_FADE_TIME;

                Vector3? playerPos = GetCachedPlayerPosition();
                float dist = playerPos.HasValue
                    ? Vector3.Distance(playerPos.Value, target.Value.Transform.position)
                    : 0f;

                _hudName.text = $"[ {target.Value.DisplayName} ]";
                _hudDist.text = $"{dist:F1}m";

                SetHudAlpha(presetColor, 1f);
                UpdateBrackets(target.Value.Transform, dist);
                _hudRoot.SetActive(true);
            }
            else if (_hudFadeTimer > 0f)
            {
                _hudFadeTimer -= Time.deltaTime;
                float alpha = Mathf.Clamp01(_hudFadeTimer / HUD_FADE_TIME);
                SetHudAlpha(presetColor, alpha);

                if (_lastTargetInfo.HasValue)
                {
                    Vector3? pp = GetCachedPlayerPosition();
                    float d = pp.HasValue
                        ? Vector3.Distance(pp.Value, _lastTargetInfo.Value.Transform.position)
                        : 0f;
                    UpdateBrackets(_lastTargetInfo.Value.Transform, d);
                }
            }
            else
            {
                _hudRoot.SetActive(false);
                _lastTargetInfo = null;
            }
        }

        private void UpdateBrackets(Transform target, float dist)
        {
            if (_bracketCorners == null || target == null) return;

            Camera cam = GetCachedCamera();
            if (cam == null) return;

            // Cache renderer lookup per target - GetComponentInChildren is expensive
            if (!_bracketRendCache.TryGetValue(target, out var rend) || rend == null)
            {
                rend = target.GetComponentInChildren<SkinnedMeshRenderer>() as Renderer
                    ?? target.GetComponentInChildren<MeshRenderer>() as Renderer;
                _bracketRendCache[target] = rend;
            }

            Vector3 worldPos = (rend != null && rend.bounds.size.sqrMagnitude > 0f)
                ? rend.bounds.center
                : target.position + Vector3.up * 1.0f;

            Vector3 viewportPos = cam.WorldToViewportPoint(worldPos);

            if (viewportPos.z < 0f)
            {
                foreach (var rt in _bracketCorners)
                    if (rt != null) rt.gameObject.SetActive(false);
                return;
            }

            foreach (var rt in _bracketCorners)
                if (rt != null) rt.gameObject.SetActive(true);

            float halfSize = Mathf.Lerp(60f, 18f, Mathf.Clamp01(dist / 30f));

            Vector2[] offsets = {
                new Vector2(-halfSize,  halfSize),
                new Vector2( halfSize,  halfSize),
                new Vector2( halfSize, -halfSize),
                new Vector2(-halfSize, -halfSize),
            };

            Vector2 canvasPt = new Vector2(
                viewportPos.x * Screen.width  - Screen.width  * 0.5f,
                viewportPos.y * Screen.height - Screen.height * 0.5f);

            for (int i = 0; i < _bracketCorners.Length; i++)
                if (_bracketCorners[i] != null)
                    _bracketCorners[i].anchoredPosition = canvasPt + offsets[i];
        }

        // Casts a sphere from the camera and returns the closest enemy or hazard.
        private TargetInfo? GetLookedAtTarget()
        {
            Camera cam = GetCachedCamera();
            if (cam == null) return null;

            float maxDist = Plugin.MaxRange.Value;
            const float SPHERE_RADIUS = 1.5f;

            int hitCount = Physics.SphereCastNonAlloc(
                cam.transform.position, SPHERE_RADIUS, cam.transform.forward,
                _raycastBuffer, maxDist);

            System.Array.Sort(_raycastBuffer, 0, hitCount,
                System.Collections.Generic.Comparer<RaycastHit>.Create(
                    (a, b) => a.distance.CompareTo(b.distance)));

            for (int i = 0; i < hitCount; i++)
            {
                var hit = _raycastBuffer[i];
                if (hit.collider == null) continue;

                var enemy = hit.collider.GetComponentInParent<EnemyAI>();
                if (enemy != null && !enemy.isEnemyDead)
                    return new TargetInfo { DisplayName = GetEnemyDisplayName(enemy), Transform = enemy.transform };
            }
            return null;
        }

        private static string GetEnemyDisplayName(EnemyAI enemy)
        {
            var scanNode = enemy.GetComponentInChildren<ScanNodeProperties>();
            if (scanNode != null && !string.IsNullOrEmpty(scanNode.headerText))
                return scanNode.headerText.ToUpper();
            return enemy.enemyType != null ? enemy.enemyType.enemyName.ToUpper() : "UNKNOWN";
        }

        private void SetHudAlpha(Color c, float alpha)
        {
            Color main   = new Color(c.r,        c.g,        c.b,        alpha);
            Color dimmed = new Color(c.r * 0.6f, c.g * 0.6f, c.b * 0.6f, alpha * 0.7f);
            if (_hudName != null) _hudName.color = main;
            if (_hudDist != null) _hudDist.color = main;
            if (_bracketCorners != null)
                foreach (var rt in _bracketCorners)
                    if (rt != null)
                        foreach (var img in rt.GetComponentsInChildren<UnityEngine.UI.Image>())
                            img.color = dimmed;
        }

        // ── Screen Overlay Construction ────────────────────────────────────────

        private void BuildOverlay()
        {
            _overlayRoot = new GameObject("RedEye_Overlay");
            Object.DontDestroyOnLoad(_overlayRoot);
            _overlayRoot.SetActive(false);

            var canvas = _overlayRoot.AddComponent<Canvas>();
            canvas.renderMode   = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 100;
            _overlayRoot.AddComponent<CanvasScaler>();

            BuildScreenTint();
            BuildStaticScanlines();
            BuildScanline();
        }

        private void BuildScreenTint()
        {
            var go = new GameObject("ScreenTint");
            go.transform.SetParent(_overlayRoot.transform, false);
            var rt = go.AddComponent<RectTransform>();
            rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero; rt.offsetMax = Vector2.zero;
            _screenTint = go.AddComponent<RawImage>();
            _screenTint.texture = Texture2D.whiteTexture;
            _screenTint.color   = Plugin.ResolvePresetColor(Plugin.Color.Value);
            _screenTint.raycastTarget = false;
        }

        private void BuildStaticScanlines()
        {
            var go = new GameObject("StaticScanlines");
            go.transform.SetParent(_overlayRoot.transform, false);
            var rt = go.AddComponent<RectTransform>();
            rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero; rt.offsetMax = Vector2.zero;
            var raw = go.AddComponent<RawImage>();
            raw.texture    = BuildStaticScanlineTex();
            raw.color      = new Color(0f, 0f, 0f, 0.18f);
            raw.uvRect     = new Rect(0, 0, Screen.width / 3f, Screen.height / 3f);
            raw.raycastTarget = false;
        }

        private void BuildScanline()
        {
            var go = new GameObject("Scanline");
            go.transform.SetParent(_overlayRoot.transform, false);
            var rt = go.AddComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 1f); rt.anchorMax = new Vector2(1f, 1f);
            rt.pivot     = new Vector2(0.5f, 1f);
            rt.sizeDelta = new Vector2(0f, SCANLINE_HEIGHT);
            rt.anchoredPosition = Vector2.zero;
            _scanline = go.AddComponent<RawImage>();
            _scanline.texture     = BuildSoftBandTex();
            _scanline.color       = new Color(1f, 1f, 1f, SCANLINE_OPACITY);
            _scanline.raycastTarget = false;
        }

        private static Texture2D BuildSoftBandTex()
        {
            const int h = 96;
            var tex = new Texture2D(1, h, TextureFormat.RGBA32, false)
                { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            for (int y = 0; y < h; y++)
                tex.SetPixel(0, y, new Color(1f, 1f, 1f, Mathf.Sin((float)y / (h - 1) * Mathf.PI)));
            tex.Apply();
            return tex;
        }

        private static Texture2D BuildStaticScanlineTex()
        {
            var tex = new Texture2D(1, 4, TextureFormat.RGBA32, false)
                { wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Point };
            tex.SetPixel(0, 0, new Color(0f, 0f, 0f, 1f));
            tex.SetPixel(0, 1, Color.clear);
            tex.SetPixel(0, 2, Color.clear);
            tex.SetPixel(0, 3, Color.clear);
            tex.Apply();
            return tex;
        }

        // ── Target HUD Construction ────────────────────────────────────────────

        private void BuildTargetHUD()
        {
            _hudRoot = new GameObject("RedEye_TargetHUD");
            Object.DontDestroyOnLoad(_hudRoot);
            _hudRoot.SetActive(false);

            // Separate canvas above the overlay so HUD is always on top.
            // ConstantPixelSize CanvasScaler enforces 1 canvas unit = 1 screen pixel
            // regardless of any global canvas scaling LC may apply.
            var canvas = _hudRoot.AddComponent<Canvas>();
            canvas.renderMode   = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 101;
            var scaler = _hudRoot.AddComponent<UnityEngine.UI.CanvasScaler>();
            scaler.uiScaleMode = UnityEngine.UI.CanvasScaler.ScaleMode.ConstantPixelSize;
            scaler.scaleFactor = 1f;
            _hudCanvasRt = _hudRoot.GetComponent<RectTransform>();

            Color preset = Plugin.ResolvePresetColor(Plugin.Color.Value);

            // ── Fixed info panel (configurable position) ───────────────────────
            var panel = new GameObject("HUD_InfoPanel");
            panel.transform.SetParent(_hudRoot.transform, false);
            _hudPanelRt = panel.AddComponent<RectTransform>();
            _hudPanelRt.anchorMin        = new Vector2(0.5f, 0f);
            _hudPanelRt.anchorMax        = new Vector2(0.5f, 0f);
            _hudPanelRt.pivot            = new Vector2(0.5f, 0f);
            _hudPanelRt.anchoredPosition = new Vector2(Plugin.HUDPositionX.Value, Plugin.HUDPositionY.Value);
            _hudPanelRt.sizeDelta        = new Vector2(280f, 56f);

            // Enemy name (large, bright, centered)
            _hudName = BuildText(panel.transform, "TGT_Name", "[ — ]",
                20, FontStyle.Bold, TextAnchor.MiddleCenter,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                new Vector2(0f, -4f), new Vector2(270f, 28f));

            // Distance readout
            _hudDist = BuildText(panel.transform, "TGT_Dist", "—",
                17, FontStyle.Bold, TextAnchor.MiddleCenter,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                new Vector2(0f, -34f), new Vector2(270f, 26f));

            // ── World-tracking corner brackets ─────────────────────────────────
            // 4 L-shaped corners anchored to canvas center, repositioned each frame.
            // 0=TL, 1=TR, 2=BR, 3=BL
            _bracketCorners = new RectTransform[4];
            for (int i = 0; i < 4; i++)
                _bracketCorners[i] = BuildBracketCorner(_hudRoot.transform, i, preset);

            SetHudAlpha(preset, 0f);
        }

        // Builds one L-shaped corner bracket using explicit arm directions.
        // cornerIndex: 0=TL, 1=TR, 2=BR, 3=BL
        // Each corner has two bars meeting at a point:
        //   TL: H goes right,  V goes down
        //   TR: H goes left,   V goes down
        //   BR: H goes left,   V goes up
        //   BL: H goes right,  V goes up
        private static RectTransform BuildBracketCorner(Transform parent, int cornerIndex, Color preset)
        {
            const float ARM   = 14f;
            const float THICK = 2f;
            Color c = new Color(preset.r, preset.g, preset.b, 0.9f);

            var root = new GameObject($"Bracket_{cornerIndex}");
            root.transform.SetParent(parent, false);
            var rt = root.AddComponent<RectTransform>();
            rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f); // center anchor
            rt.pivot     = new Vector2(0.5f, 0.5f);
            rt.sizeDelta = Vector2.zero;
            rt.anchoredPosition = Vector2.zero;

            // H arm direction: TL(0) and BL(3) go right (+1), TR(1) and BR(2) go left (-1)
            float hDir = (cornerIndex == 0 || cornerIndex == 3) ? 1f : -1f;
            // V arm direction: TL(0) and TR(1) go down (-1), BR(2) and BL(3) go up (+1)
            float vDir = (cornerIndex == 0 || cornerIndex == 1) ? -1f : 1f;

            // H bar: centered at (ARM/2 * hDir, 0) relative to corner root
            var h = new GameObject("H");
            h.transform.SetParent(root.transform, false);
            var hRt = h.AddComponent<RectTransform>();
            hRt.anchorMin = hRt.anchorMax = new Vector2(0.5f, 0.5f);
            hRt.pivot     = new Vector2(0.5f, 0.5f);
            hRt.anchoredPosition = new Vector2(ARM * 0.5f * hDir, 0f);
            hRt.sizeDelta = new Vector2(ARM, THICK);
            h.AddComponent<UnityEngine.UI.Image>().color = c;

            // V bar: centered at (0, ARM/2 * vDir) relative to corner root
            var v = new GameObject("V");
            v.transform.SetParent(root.transform, false);
            var vRt = v.AddComponent<RectTransform>();
            vRt.anchorMin = vRt.anchorMax = new Vector2(0.5f, 0.5f);
            vRt.pivot     = new Vector2(0.5f, 0.5f);
            vRt.anchoredPosition = new Vector2(0f, ARM * 0.5f * vDir);
            vRt.sizeDelta = new Vector2(THICK, ARM);
            v.AddComponent<UnityEngine.UI.Image>().color = c;

            return rt;
        }

        private static UnityEngine.UI.Text BuildText(
            Transform parent, string goName, string defaultText,
            int fontSize, FontStyle style, TextAnchor alignment,
            Vector2 anchorMin, Vector2 anchorMax, Vector2 pivot,
            Vector2 anchoredPos, Vector2 sizeDelta)
        {
            var go = new GameObject(goName);
            go.transform.SetParent(parent, false);
            var rt = go.AddComponent<RectTransform>();
            rt.anchorMin        = anchorMin;
            rt.anchorMax        = anchorMax;
            rt.pivot            = pivot;
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta        = sizeDelta;
            var t = go.AddComponent<UnityEngine.UI.Text>();
            t.text      = defaultText;
            t.font      = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            t.fontSize  = fontSize;
            t.fontStyle = style;
            t.alignment = alignment;
            t.color     = Color.white;
            t.raycastTarget = false;
            return t;
        }
    }
}
