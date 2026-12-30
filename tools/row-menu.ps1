# Opens the menu of a torrent's row without the mouse. Used by screenshots.ps1 and tests/ui/ui-tests.ps1; needs
# Windows PowerShell 5.1.
# The row menu is a context flyout, which UI Automation opens with IUIAutomationElement3.ShowContextMenu. That
# interface is not in System.Windows.Automation, so the UIAutomationClient type library is converted once.
function Show-RowMenu([long]$Window, [string]$Name) {
    if (-not ('RowMenu' -as [type])) {
        $dir = Join-Path $env:TEMP 'wintor-row-menu'
        New-Item -ItemType Directory -Force $dir | Out-Null
        $interop = Join-Path $dir 'Interop.UIAutomationClient.dll'
        if (-not (Test-Path $interop)) {
            Add-Type @'
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
public class TypeLibSink : ITypeLibImporterNotifySink {
    [DllImport("oleaut32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void LoadTypeLibEx(string file, int kind, out ITypeLib library);
    public void ReportEvent(ImporterEventKind kind, int code, string message) { }
    public Assembly ResolveRef(object library) { return null; }
    public static void Convert(string source, string path) {
        ITypeLib library;
        LoadTypeLibEx(source, 2, out library); // REGKIND_NONE
        var assembly = (System.Reflection.Emit.AssemblyBuilder)new TypeLibConverter().ConvertTypeLibToAssembly(
            library, path, TypeLibImporterFlags.None, new TypeLibSink(), null, null, "Interop.UIAutomationClient", null);
        assembly.Save(System.IO.Path.GetFileName(path));
    }
}
'@
            [TypeLibSink]::Convert("$env:windir\System32\UIAutomationCore.dll", $interop)
        }
        Add-Type -Path $interop
        Add-Type -ReferencedAssemblies $interop @'
using System;
using Interop.UIAutomationClient;
public static class RowMenu {
    public static void Show(long window, string name) {
        var automation = new CUIAutomation8();
        var rows = automation.ElementFromHandle(new IntPtr(window)).FindAll(TreeScope.TreeScope_Descendants,
            automation.CreatePropertyCondition(30003, 50007)); // ControlType = ListItem
        for (int i = 0; i < rows.Length; i++) {
            var row = rows.GetElement(i);
            if (row.CurrentName != null && row.CurrentName.StartsWith(name)) { ((IUIAutomationElement3)row).ShowContextMenu(); return; }
        }
        throw new InvalidOperationException("No row " + name);
    }
}
'@
    }
    [RowMenu]::Show($Window, $Name)
    Start-Sleep -Milliseconds 600
}
