using LethalConfig;
using LethalConfig.ConfigItems;
using LethalConfig.ConfigItems.Options;

namespace RedEye
{
    public static class LethalConfigHelper
    {
        public static void Register()
        {
            // Visual
            LethalConfigManager.AddConfigItem(new EnumDropDownConfigItem<ColorPreset>(Plugin.Color, new EnumDropDownOptions
            {
                Name = "Color Preset",
                RequiresRestart = false
            }));
            LethalConfigManager.AddConfigItem(new FloatSliderConfigItem(Plugin.ScreenTintOpacity, new FloatSliderOptions
            {
                Name = "Screen Tint Opacity",
                Min = 0f,
                Max = 0.2f,
                RequiresRestart = false
            }));
            LethalConfigManager.AddConfigItem(new FloatSliderConfigItem(Plugin.GlowIntensity, new FloatSliderOptions
            {
                Name = "Glow Intensity",
                Min = 0.1f,
                Max = 3.0f,
                RequiresRestart = false
            }));

            // Behavior
            LethalConfigManager.AddConfigItem(new FloatSliderConfigItem(Plugin.MaxRange, new FloatSliderOptions
            {
                Name = "Max Range (meters)",
                Min = 25f,
                Max = 500f,
                RequiresRestart = false
            }));
            LethalConfigManager.AddConfigItem(new BoolCheckBoxConfigItem(Plugin.IncludeHazards, new BoolCheckBoxOptions
            {
                Name = "Include Map Hazards",
                RequiresRestart = false
            }));
            LethalConfigManager.AddConfigItem(new BoolCheckBoxConfigItem(Plugin.EnableScanline, new BoolCheckBoxOptions
            {
                Name = "Enable Scanline",
                RequiresRestart = false
            }));
            LethalConfigManager.AddConfigItem(new BoolCheckBoxConfigItem(Plugin.EnableTargetHUD, new BoolCheckBoxOptions
            {
                Name = "Enable Target HUD",
                RequiresRestart = false
            }));
            LethalConfigManager.AddConfigItem(new FloatSliderConfigItem(Plugin.HUDPositionX, new FloatSliderOptions
            {
                Name = "Entity HUD Text: Position X",
                Min = -800f,
                Max = 800f,
                RequiresRestart = false
            }));
            LethalConfigManager.AddConfigItem(new FloatSliderConfigItem(Plugin.HUDPositionY, new FloatSliderOptions
            {
                Name = "Entity HUD Text: Position Y",
                Min = 0f,
                Max = 900f,
                RequiresRestart = false
            }));
        }
    }
}
