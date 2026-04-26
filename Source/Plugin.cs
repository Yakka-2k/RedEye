using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace RedEye
{
    public enum ColorPreset { Ruby, Emerald, Lapis, Amethyst, Amber }

    [BepInPlugin(MyPluginInfo.PLUGIN_GUID, MyPluginInfo.PLUGIN_NAME, MyPluginInfo.PLUGIN_VERSION)]
    [BepInDependency("com.rune580.LethalCompanyInputUtils", BepInDependency.DependencyFlags.HardDependency)]
    [BepInDependency("ainavt.lc.lethalconfig", BepInDependency.DependencyFlags.SoftDependency)]
    public class Plugin : BaseUnityPlugin
    {
        internal static new ManualLogSource Logger;
        internal static RedEyeInputActions InputActions;
        internal static RedEyeController ControllerInstance;

        // Visual
        internal static ConfigEntry<ColorPreset> Color;
        internal static ConfigEntry<float> ScreenTintOpacity;
        internal static ConfigEntry<float> GlowIntensity;

        // Behavior
        internal static ConfigEntry<float> MaxRange;
        internal static ConfigEntry<bool> IncludeHazards;
        internal static ConfigEntry<bool> EnableScanline;
        internal static ConfigEntry<bool> EnableTargetHUD;
        internal static ConfigEntry<float> HUDPositionX;
        internal static ConfigEntry<float> HUDPositionY;

        private static GameObject runnerObject = null;

        private void Awake()
        {
            Logger = base.Logger;
            Logger.LogInfo($"Plugin {MyPluginInfo.PLUGIN_GUID} is loaded!");

            new Harmony(MyPluginInfo.PLUGIN_GUID).PatchAll();

            // Visual
            Color = Config.Bind("Visual", "Color", ColorPreset.Ruby,
                "Color preset for the entity highlight and screen tint.\nOptions: Ruby, Emerald, Lapis, Amethyst, Amber.");
            ScreenTintOpacity = Config.Bind("Visual", "ScreenTintOpacity", 0.03f,
                new ConfigDescription(
                    "Opacity of the full-screen color tint when active. Simulates a goggles/filter effect.\nValid range: 0.0 to 0.2.",
                    new AcceptableValueRange<float>(0f, 0.2f)));
            GlowIntensity = Config.Bind("Visual", "GlowIntensity", 1.0f,
                new ConfigDescription(
                    "Multiplier for the overall glow brightness on entities. Lower values reduce how strongly entities are highlighted.\nValid range: 0.1 to 3.0.",
                    new AcceptableValueRange<float>(0.1f, 3.0f)));

            // Behavior
            MaxRange = Config.Bind("Behavior", "MaxRange", 200f,
                new ConfigDescription(
                    "Maximum distance (in meters) at which entities will glow. Default is far enough for outdoor entities.\nValid range: 25 to 500.",
                    new AcceptableValueRange<float>(25f, 500f)));
            IncludeHazards = Config.Bind("Behavior", "IncludeHazards", true,
                "Highlight map hazards (Turrets, Landmines, Spike Traps) in addition to enemies.");
            EnableScanline = Config.Bind("Behavior", "EnableScanline", true,
                "Show a soft CRT-style scanline that sweeps from top to bottom of the screen.");
            EnableTargetHUD = Config.Bind("Behavior", "EnableTargetHUD", true,
                "Display a tactical HUD readout showing the name and distance of the enemy you are directly looking at.");
            HUDPositionX = Config.Bind("Visual", "HUDPositionX", 0f,
                new ConfigDescription(
                    "Horizontal offset of the Entity HUD Text from screen center. Negative = left, Positive = right.\nValid range: -800 to 800.",
                    new AcceptableValueRange<float>(-800f, 800f)));
            HUDPositionY = Config.Bind("Visual", "HUDPositionY", 250f,
                new ConfigDescription(
                    "Vertical offset of the Entity HUD Text from the bottom of the screen.\nValid range: 0 to 900.",
                    new AcceptableValueRange<float>(0f, 900f)));

            if (BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey("ainavt.lc.lethalconfig"))
            {
                LethalConfigHelper.Register();
                Logger.LogInfo("RedEye: LethalConfig registered.");
            }

            InputActions = new RedEyeInputActions();
            InputActions.Enable();

            ControllerInstance = new RedEyeController();

            SceneManager.sceneLoaded += OnSceneLoaded;
        }

        private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            Logger.LogInfo($"RedEye: Scene loaded - {scene.name}");
            if (runnerObject == null)
            {
                runnerObject = new GameObject("RedEye_Runner");
                runnerObject.AddComponent<RedEyeRunner>();
                GameObject.DontDestroyOnLoad(runnerObject);
                Logger.LogInfo("RedEye: Runner created.");
            }
        }

        internal static Color ResolvePresetColor(ColorPreset preset)
        {
            switch (preset)
            {
                case ColorPreset.Ruby:     return new Color(1.0f, 0.05f, 0.1f);
                case ColorPreset.Emerald:  return new Color(0.0f, 1.0f, 0.2f);
                case ColorPreset.Lapis:    return new Color(0.1f, 0.3f, 1.0f);
                case ColorPreset.Amethyst: return new Color(0.6f, 0.0f, 1.0f);
                case ColorPreset.Amber:    return new Color(1.0f, 0.6f, 0.0f);
                default:                   return new Color(1.0f, 0.05f, 0.1f);
            }
        }
    }
}
