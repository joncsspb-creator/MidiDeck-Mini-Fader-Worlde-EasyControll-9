using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

internal static class Program
{
    private const string Dll = "VoicemeeterRemote.dll";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectory(string lpPathName);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int VBVMR_Login();

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int VBVMR_GetVoicemeeterType(out int type);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int VBVMR_GetVoicemeeterVersion(out int version);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int VBVMR_IsParametersDirty();

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int VBVMR_GetParameterFloat([MarshalAs(UnmanagedType.LPStr)] string name, out float value);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int VBVMR_SetParameterFloat([MarshalAs(UnmanagedType.LPStr)] string name, float value);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int VBVMR_SetParameters([MarshalAs(UnmanagedType.LPStr)] string script);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int VBVMR_Logout();

    private static readonly StringBuilder Log = new StringBuilder();

    private static void Say(string s)
    {
        Console.WriteLine(s);
        Log.AppendLine(s);
    }

    private static float Read(string name)
    {
        float v;
        int rc = VBVMR_GetParameterFloat(name, out v);
        return rc >= 0 ? v : float.NaN;
    }

    private static int Main()
    {
        Say("probe v3: " + (IntPtr.Size == 8 ? "x64" : "x86") + ", user=" + Environment.UserName);

        foreach (string d in new[] { @"C:\Program Files (x86)\VB\Voicemeeter", @"C:\Program Files\VB\Voicemeeter" })
        {
            string p = Path.Combine(d, Dll);
            if (File.Exists(p)) { SetDllDirectory(d); Say("dll: " + p); break; }
        }

        try
        {
            int rc = VBVMR_Login();
            Say("login rc=" + rc);
            if (rc < 0) { Finish(); return 0; }

            int type, version;
            VBVMR_GetVoicemeeterType(out type);
            VBVMR_GetVoicemeeterVersion(out version);
            Say("type=" + type + " version=" + ((version >> 24) & 0xFF) + "." + ((version >> 16) & 0xFF) + "." + ((version >> 8) & 0xFF));

            float original = Read("Strip[0].Gain");
            Say("A. initial Strip[0].Gain = " + original.ToString("F2") + " dirty=" + VBVMR_IsParametersDirty());

            // гипотеза 1: set + сброс dirty + повторное чтение
            int setRc = VBVMR_SetParameterFloat("Strip[0].Gain", -6f);
            Thread.Sleep(300);
            int dirty = VBVMR_IsParametersDirty();
            float afterDirty = Read("Strip[0].Gain");
            Say("B. SetParameterFloat rc=" + setRc + ", then dirty=" + dirty + ", read = " + afterDirty.ToString("F2"));

            // гипотеза 2: пакетный SetParameters
            int batchRc = VBVMR_SetParameters("Strip[0].Gain=-12.0;");
            Thread.Sleep(300);
            int dirty2 = VBVMR_IsParametersDirty();
            float afterBatch = Read("Strip[0].Gain");
            Say("C. SetParameters rc=" + batchRc + ", then dirty=" + dirty2 + ", read = " + afterBatch.ToString("F2"));

            // гипотеза 3: повторный set тем же значением (накопление в очереди)
            int setRc2 = VBVMR_SetParameterFloat("Strip[0].Gain", -20f);
            Thread.Sleep(600);
            VBVMR_IsParametersDirty();
            float after2 = Read("Strip[0].Gain");
            Say("D. SetParameterFloat(-20) rc=" + setRc2 + ", dirty drained, read = " + after2.ToString("F2"));

            // mute для контроля
            float mute = Read("Strip[0].Mute");
            int muteRc = VBVMR_SetParameterFloat("Strip[0].Mute", mute > 0.5f ? 0f : 1f);
            Thread.Sleep(400);
            VBVMR_IsParametersDirty();
            float muteAfter = Read("Strip[0].Mute");
            Say("E. Mute: was " + mute.ToString("F0") + ", set rc=" + muteRc + ", read = " + muteAfter.ToString("F0"));

            // восстановление
            VBVMR_SetParameterFloat("Strip[0].Gain", original);
            VBVMR_SetParameterFloat("Strip[0].Mute", mute);
            Thread.Sleep(200);
            Say("restored: gain=" + Read("Strip[0].Gain").ToString("F2") + " mute=" + Read("Strip[0].Mute").ToString("F0"));

            VBVMR_Logout();
        }
        catch (Exception ex)
        {
            Say("exception: " + ex.Message);
        }

        Finish();
        return 0;
    }

    private static void Finish()
    {
        try { File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "vmprobe32-result.txt"), Log.ToString(), new UTF8Encoding(false)); }
        catch { }
    }
}
