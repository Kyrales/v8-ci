using System.Windows.Controls;

namespace V8Ci.Gui.Views;

public sealed class ProjectFilesTreePanel : VirtualizingStackPanel
{
    internal void Reveal(int index) => BringIndexIntoView(index);
}
