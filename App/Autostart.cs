using Microsoft.Win32;

namespace MidiDeck.App;

public static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "MidiDeck";

    public static string ExePath => Environment.ProcessPath ?? "";

    /// <summary>Команда автозапуска: учитывает, запущены ли мы через dotnet-хост.</summary>
    public static string Command
    {
        get
        {
            var exe = ExePath;
            var dll = System.Reflection.Assembly.GetEntryAssembly()?.Location ?? "";
            if (exe.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase) && dll.Length > 0)
                return $"\"{exe}\" \"{dll}\" --tray";
            return $"\"{exe}\" --tray";
        }
    }

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, false);
            var value = key?.GetValue(ValueName) as string;
            return !string.IsNullOrWhiteSpace(value);
        }
    }

    public static void Enable()
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, true);
        key?.SetValue(ValueName, Command);
    }

    public static void Disable()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, true);
        key?.DeleteValue(ValueName, false);
    }

    public static void Toggle()
    {
        if (IsEnabled) Disable();
        else Enable();
    }

    public static string RegistryValue
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, false);
            return key?.GetValue(ValueName) as string ?? "";
        }
    }
}
