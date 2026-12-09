using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Xml;
using Windows.UI.Notifications;

internal static class Toasts
{
    private const string AppId = "PRAlert.Desktop";
    private static ToastNotifier notifier;

    internal static void Show(string title, string body, string url)
    {
        if (notifier == null)
        {
            RegisterShortcut();
            notifier = ToastNotificationManager.CreateToastNotifier(AppId);
        }
        var xml = new Windows.Data.Xml.Dom.XmlDocument();
        xml.LoadXml(Payload(title, body, url));
        notifier.Show(new ToastNotification(xml));
    }

    internal static string Payload(string title, string body, string url)
    {
        Uri target;
        if (!Uri.TryCreate(url, UriKind.Absolute, out target) || target.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("Expected an HTTPS notification target.");
        var buffer = new StringBuilder();
        using (var writer = XmlWriter.Create(buffer, new XmlWriterSettings { OmitXmlDeclaration = true }))
        {
            writer.WriteStartElement("toast");
            writer.WriteAttributeString("activationType", "protocol");
            writer.WriteAttributeString("launch", target.AbsoluteUri);
            writer.WriteStartElement("visual");
            writer.WriteStartElement("binding");
            writer.WriteAttributeString("template", "ToastGeneric");
            writer.WriteElementString("text", title);
            writer.WriteElementString("text", body);
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();
        }
        return buffer.ToString();
    }

    // A per-user Start menu link identifies the sender. The stub CLSID enables
    // Action Center persistence; HTTPS protocol activation needs no COM server.
    private static void RegisterShortcut()
    {
        Marshal.ThrowExceptionForHR(SetCurrentProcessExplicitAppUserModelID(AppId));
        string programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        Directory.CreateDirectory(programs);
        string exe = System.Windows.Forms.Application.ExecutablePath;
        var link = (IShellLink)new ShellLink();
        try
        {
            link.SetPath(exe);
            link.SetDescription("GitHub pull request alerts");
            link.SetIconLocation(exe, 0);
            var store = (IPropertyStore)link;
            var id = new PropertyKey(5);
            var clsid = new PropertyKey(26);
            Guid activator = new Guid("2763C780-3C2D-48BB-9969-675CE645E92D");
            var str = new Variant { Type = 31, Pointer = Marshal.StringToCoTaskMemUni(AppId) };
            try { store.SetValue(ref id, ref str); }
            finally { Marshal.FreeCoTaskMem(str.Pointer); }
            var guid = new Variant { Type = 72, Pointer = Marshal.AllocCoTaskMem(16) };
            try
            {
                Marshal.StructureToPtr(activator, guid.Pointer, false);
                store.SetValue(ref clsid, ref guid);
            }
            finally { Marshal.FreeCoTaskMem(guid.Pointer); }
            store.Commit();
            ((IPersistFile)link).Save(Path.Combine(programs, "PR Alert.lnk"), true);
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey
    {
        public Guid Format;
        public uint Id;
        public PropertyKey(uint id)
        {
            Format = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
            Id = id;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Variant
    {
        public ushort Type, Reserved1, Reserved2, Reserved3;
        public IntPtr Pointer, Padding;
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    // Method order follows IShellLinkW and IPropertyStore in the Windows SDK.
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLink
    {
        void GetPath(IntPtr buffer, int length, IntPtr data, uint flags);
        void GetIDList(out IntPtr list);
        void SetIDList(IntPtr list);
        void GetDescription(IntPtr buffer, int length);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetWorkingDirectory(IntPtr buffer, int length);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string path);
        void GetArguments(IntPtr buffer, int length);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short key);
        void SetHotkey(short key);
        void GetShowCmd(out int cmd);
        void SetShowCmd(int cmd);
        void GetIconLocation(IntPtr buffer, int length, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out Variant value);
        void SetValue(ref PropertyKey key, ref Variant value);
        void Commit();
    }
}
