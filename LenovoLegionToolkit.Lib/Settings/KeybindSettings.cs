using System.Collections.Generic;
using LenovoLegionToolkit.Lib.Controllers.Keybind;

namespace LenovoLegionToolkit.Lib.Settings;

public class KeybindSettings() : AbstractSettings<KeybindSettings.KeybindSettingsStore>("keybinds.json")
{
    public class KeybindSettingsStore
    {
        public bool IsEnabled { get; set; }
        public List<KeybindBinding> Bindings { get; set; } = [];
    }
}
