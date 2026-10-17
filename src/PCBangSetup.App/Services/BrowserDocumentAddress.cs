using System.Runtime.InteropServices;
using Accessibility;

namespace PCBangSetup.App.Services;

/// <summary>Chromium exposes its document URL through MSAA even when UIA omits
/// ValuePattern. Only document values are read; input values are never inspected.</summary>
public static class BrowserDocumentAddress
{
    public static string Read(IntPtr window, string displayed, Action<string>? diagnostic = null)
    {
        if (window == IntPtr.Zero || string.IsNullOrWhiteSpace(displayed)) return "";
        IAccessible? root = null;
        try
        {
            var id = typeof(IAccessible).GUID;
            int result = AccessibleObjectFromWindow(window, unchecked((uint)-4), ref id, out root);
            diagnostic?.Invoke($"MSAA root HRESULT={result:X8}; available={root != null}");
            if (result != 0 || root == null) return "";
            int remaining = 256;
            string full = Find(root, displayed, 0, ref remaining, diagnostic);
            diagnostic?.Invoke($"MSAA visited={256 - remaining}; matched={full.Length > 0}");
            return full;
        }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException or InvalidCastException or ArgumentException)
        { diagnostic?.Invoke($"MSAA error={ex.GetType().Name}; HRESULT={ex.HResult:X8}"); return ""; }
        finally { Release(root); }
    }

    private static string Find(IAccessible node, string displayed, int depth, ref int remaining, Action<string>? diagnostic)
    {
        if (depth >= 32 || --remaining < 0) return "";
        object[] children = [];
        try
        {
            int state = Convert.ToInt32(node.get_accState(0));
            if ((state & (0x8000 | 0x10000)) != 0) return ""; // Invisible or offscreen.
            if (Convert.ToInt32(node.get_accRole(0)) == 15) // ROLE_SYSTEM_DOCUMENT
            {
                string full = node.get_accValue(0) ?? "";
                bool matches = BrowserDetection.DocumentAddressMatches(displayed, full);
                diagnostic?.Invoke($"MSAA document depth={depth}; https={Uri.TryCreate(full, UriKind.Absolute, out var uri) && uri.Scheme == "https"}; displayedHostMatches={matches}");
                return matches ? full : "";
            }
            // Stop before document contents. This walk never reads an edit/password value.
            int count = Math.Clamp(node.accChildCount, 0, 256);
            if (count == 0) return "";
            children = new object[count];
            if (AccessibleChildren(node, 0, count, children, out int obtained) < 0) return "";
            for (int i = 0; i < obtained && remaining > 0; i++)
                if (children[i] is IAccessible child)
                {
                    string full = Find(child, displayed, depth + 1, ref remaining, diagnostic);
                    if (full.Length > 0) return full;
                }
        }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException or InvalidCastException or ArgumentException or FormatException)
        { diagnostic?.Invoke($"MSAA node error={ex.GetType().Name}; HRESULT={ex.HResult:X8}; depth={depth}"); }
        finally { foreach (var child in children) Release(child); }
        return "";
    }

    private static void Release(object? value)
    {
        if (value != null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
    }

    [DllImport("oleacc.dll")]
    private static extern int AccessibleObjectFromWindow(IntPtr window, uint objectId, ref Guid interfaceId,
        [MarshalAs(UnmanagedType.Interface)] out IAccessible? accessible);
    [DllImport("oleacc.dll")]
    private static extern int AccessibleChildren(IAccessible container, int start, int count,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] object[] children, out int obtained);
}
