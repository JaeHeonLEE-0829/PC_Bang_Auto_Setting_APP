using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace PCBangSetup.App.Services;

// AnyDesk custom controls expose HWNDs but no UIA patterns. No global mouse input.
internal static class AnyDeskAccessibleControls
{
    public static bool SameAuthenticationDialog(int processId, params IntPtr[] controls)
    {
        if (controls.Length == 0 || controls.Any(h => h == IntPtr.Zero)) return false;
        IntPtr parent = GetParent(controls[0]);
        if (!MatchesClass(ClassName(parent), "ad_modal_dlg")) return false;
        return controls.All(h => GetParent(h) == parent && IsWindowVisible(h) && IsWindowEnabled(h) && OwnedBy(h, processId));
    }
    public static bool MatchesClass(string value, string prefix) => Regex.IsMatch(value, "^" + Regex.Escape(prefix) + "#[0-9]+\\s*$");
    public static bool IsRememberCheckbox(IntPtr h) => MatchesClass(ClassName(h), "ad_checkbox") && AnyDeskAutomation.IsRememberLoginLabel(Label(h));
    public static bool IsSubmitButton(IntPtr h) => MatchesClass(ClassName(h), "basic_button") && AnyDeskAutomation.IsSubmitLabel(Label(h));
    public static bool Click(IntPtr h)
    {
        if (!GetClientRect(h, out var r) || r.Right <= 0 || r.Bottom <= 0) return false;
        var point = new IntPtr((r.Right / 2 & 0xFFFF) | (r.Bottom / 2 << 16));
        if (SendMessageTimeout(h, 0x201, new IntPtr(1), point, 2, 500, out _) == IntPtr.Zero) return false;
        return SendMessageTimeout(h, 0x202, IntPtr.Zero, point, 2, 500, out _) != IntPtr.Zero;
    }
    private static bool OwnedBy(IntPtr h, int id) { GetWindowThreadProcessId(h, out uint pid); return pid == id; }
    private static string ClassName(IntPtr h) { var text = new StringBuilder(256); GetClassName(h, text, text.Capacity); return text.ToString(); }
    private static string Label(IntPtr h) { var text = new StringBuilder(256); GetWindowText(h, text, text.Capacity); return text.ToString(); }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr h);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr h, out Rect rect);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder name, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder name, int length);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out UIntPtr result);
}
