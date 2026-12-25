using Lv6.Remark.Presentation.Theming;

namespace Lv6.Remark.Presentation.Views;

public partial class EditorView
{
    private readonly SurfaceMotion _editorSidebarMotion = new();
    private readonly SurfaceMotion _editorSettingsMotion = new();

    private void UpdateEditorSidebarMotion(bool open, bool settingsOpen)
    {
        _editorSidebarMotion.SetOpen(SidebarContent, open, IsLoaded && !_narrowLayout, visible =>
        {
            RightSidebar.Classes.Set("open", visible);
            SidebarContent.IsVisible = visible;
        });
        _editorSettingsMotion.SetOpen(ApplicationSettings, settingsOpen, IsLoaded,
            visible => ApplicationSettings.IsVisible = visible, scale: true);
    }
}
