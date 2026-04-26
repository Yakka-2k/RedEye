using System;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEngine;
using UnityEngine.InputSystem;

namespace RedEye
{
    public class RedEyeRunner : MonoBehaviour
    {
        public static RedEyeRunner Instance { get; private set; }

        private AudioSource _audioSource;
        private AudioClip _clickClip;

        private void Awake()
        {
            Instance = this;
            Plugin.Logger.LogInfo("RedEye: Runner Awake.");

            _audioSource = gameObject.AddComponent<AudioSource>();
            _audioSource.playOnAwake = false;
            _audioSource.spatialBlend = 0f;
            _audioSource.volume = 1.0f;

            LoadClickClip();
            CleanupLegacyFiles();
        }

        private void Start()
        {
            Plugin.Logger.LogInfo("RedEye: Runner Start.");
        }

        private void Update()
        {
            if (Plugin.InputActions != null && Plugin.InputActions.ToggleKey.WasPressedThisFrame())
            {
                Plugin.Logger.LogInfo("RedEye: Toggle via InputUtils.");
                Plugin.ControllerInstance?.Toggle();
            }
            else if (Keyboard.current != null && Keyboard.current.periodKey.wasPressedThisFrame)
            {
                Plugin.Logger.LogInfo("RedEye: Toggle via raw keyboard.");
                Plugin.ControllerInstance?.Toggle();
            }

            Plugin.ControllerInstance?.Tick(Time.deltaTime);
        }

        // Glow colors are applied in LateUpdate so they run after all enemy AI Update()
        // calls. This ensures our MaterialPropertyBlock overrides any color the AI set
        // on its renderer during the same frame.
        private void LateUpdate()
        {
            Plugin.ControllerInstance?.ApplyGlowColors();
        }
        // Read embedded WAV bytes and decode in-memory. Synchronous - no coroutine,
        // no UnityWebRequest, no file extraction needed.
        private void LoadClickClip()
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                string resourceName = asm.GetManifestResourceNames()
                    .FirstOrDefault(n => n.EndsWith("ButtonClick.wav", StringComparison.OrdinalIgnoreCase));

                if (string.IsNullOrEmpty(resourceName))
                {
                    Plugin.Logger.LogError("RedEye: ButtonClick.wav not embedded in assembly.");
                    return;
                }

                byte[] wavBytes;
                using (var stream = asm.GetManifestResourceStream(resourceName))
                using (var ms = new MemoryStream())
                {
                    if (stream == null) return;
                    stream.CopyTo(ms);
                    wavBytes = ms.ToArray();
                }

                _clickClip = WavLoader.LoadFromBytes(wavBytes, "RedEye_ButtonClick");
                if (_clickClip != null)
                    Plugin.Logger.LogInfo("RedEye: Click sound loaded.");
                else
                    Plugin.Logger.LogError("RedEye: WAV decode failed - check format.");
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError($"RedEye: Audio load failed - {ex.Message}");
            }
        }

        // Remove the OGG temp file from earlier mod versions if it's still hanging around
        private static void CleanupLegacyFiles()
        {
            try
            {
                string dllDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                string oldOgg = Path.Combine(dllDir, "RedEye_ButtonClick.ogg");
                if (File.Exists(oldOgg)) File.Delete(oldOgg);
            }
            catch { /* non-critical */ }
        }

        public void PlayClick()
        {
            if (_clickClip != null && _audioSource != null)
                _audioSource.PlayOneShot(_clickClip);
        }
    }
}