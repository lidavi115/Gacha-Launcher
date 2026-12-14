namespace GachaLauncher;

static class TrayContext
{
    // UIAutomationCore type library. Skip unused methods following IUnknown.
    [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomation
    {
        void _VtblGap1_3();
        [return: MarshalAs(UnmanagedType.Interface)] IUIAutomationElement3 ElementFromHandle(IntPtr handle);
        void _VtblGap2_14();
        [return: MarshalAs(UnmanagedType.Interface)] object CreateTrueCondition();
    }
    [ComImport, Guid("14314595-b4bc-4055-95f2-58f2e42c9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface Elements
    {
        int Length { get; }
        IUIAutomationElement3 GetElement(int index);
    }
    [ComImport, Guid("8471df34-aee0-4a01-a7de-7db9af12c296"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomationElement3
    {
        void _VtblGap1_3();
        Elements FindAll(int scope,[MarshalAs(UnmanagedType.Interface)]object condition);
        void _VtblGap2_13();
        int CurrentProcessId { get; }
        void _VtblGap3_2();
        [return: MarshalAs(UnmanagedType.BStr)] string GetName();
        void _VtblGap4_5();
        [return: MarshalAs(UnmanagedType.BStr)] string GetCurrentAutomationId();
        void _VtblGap5_61();
        void ShowContextMenu();
    }
    internal static bool Show(IntPtr parent, string name, int explorer, CancellationToken token)
    {
        var type = Type.GetTypeFromCLSID(new Guid("ff48dba4-60ef-4201-aa87-54103eef594e"),true)!;
        var uia = (IUIAutomation)Activator.CreateInstance(type)!;
        var all = uia.ElementFromHandle(parent).FindAll(4,uia.CreateTrueCondition());
        IUIAutomationElement3? match = null;
        for(int i=0;i<all.Length;i++)
        {
            var icon = all.GetElement(i);
            if(icon.CurrentProcessId != explorer || icon.GetCurrentAutomationId() != "NotifyItemIcon" || icon.GetName() != name) continue;
            if(match != null) return false;
            match = icon;
        }
        if(match == null || token.IsCancellationRequested) return false;
        match.ShowContextMenu();
        return true;
    }
}
