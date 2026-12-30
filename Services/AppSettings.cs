using System.IO;
using System.Text.Json;

namespace ZJie.Services;

public sealed class AppSettings
{
    public uint HotkeyModifiers { get; set; } = HotkeyUtil.DefaultModifiers;
    public uint HotkeyKey { get; set; } = HotkeyUtil.DefaultKey;
    public bool AutoStart { get; set; }
    public bool OcrNewline { get; set; } = true;
    public bool AutoSaveMemory { get; set; } = true;

    private static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ZJie");
    private static string FilePath => Path.Combine(Dir, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath));
                if (s != null)
                {
                    s.HotkeyModifiers &= HotkeyUtil.ModifierMask;
                    if (s.HotkeyModifiers == 0 || !HotkeyUtil.IsSupportedKey(s.HotkeyKey))
                    {
                        s.HotkeyModifiers = HotkeyUtil.DefaultModifiers;
                        s.HotkeyKey = HotkeyUtil.DefaultKey;
                    }
                    return s;
                }
            }
        }
        catch
        {
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
        }
    }
}
