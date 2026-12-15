using System.Runtime.InteropServices.JavaScript;
using NetWasm.UI.Browser;

namespace TerraScale.Apps.UIKit.Samples.Inbox;

public static partial class Program
{
    [JSExport("start")]
    public static void Start() => BrowserApp.Start(new InboxApp(), "#inbox");
}
