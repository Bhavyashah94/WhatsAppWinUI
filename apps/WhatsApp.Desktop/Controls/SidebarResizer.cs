using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace WhatsApp.Desktop.Controls;

/// <summary>
/// Lightweight WinUI 3 resize grip that displays the horizontal west-east resize cursor.
/// </summary>
public sealed class SidebarResizer : Grid
{
    public SidebarResizer()
    {
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        AutomationProperties.SetName(this, "Resize the chat list panel");
    }
}
