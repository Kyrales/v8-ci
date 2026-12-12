using System.Windows;
using System.Windows.Media;
using V8Ci.Gui.ProjectFiles;

namespace V8Ci.Gui.Views;

public sealed class ProjectFilesSymbol : FrameworkElement
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(nameof(Kind), typeof(ProjectFileKind), typeof(ProjectFilesSymbol),
        new FrameworkPropertyMetadata(ProjectFileKind.Directory, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty CleanupProperty = DependencyProperty.Register(nameof(Cleanup), typeof(ProjectFileCleanup), typeof(ProjectFilesSymbol),
        new FrameworkPropertyMetadata(ProjectFileCleanup.None, FrameworkPropertyMetadataOptions.AffectsRender));
    public ProjectFileKind Kind { get => (ProjectFileKind)GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public ProjectFileCleanup Cleanup { get => (ProjectFileCleanup)GetValue(CleanupProperty); set => SetValue(CleanupProperty, value); }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        var pen = new Pen(TryFindResource("SuccessBrush") as Brush ?? Brushes.MediumAquamarine, 1.5)
        { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        drawing.PushTransform(new ScaleTransform(ActualWidth / 28, ActualHeight / 24));
        var folder = Cleanup is ProjectFileCleanup.Directory or ProjectFileCleanup.Contents || Cleanup == ProjectFileCleanup.None && Kind == ProjectFileKind.Directory;
        var file = Cleanup == ProjectFileCleanup.File || Cleanup == ProjectFileCleanup.None && Kind == ProjectFileKind.File;
        if (folder) Draw("M2,6 H10 L13,9 H24 V21 H2 Z", pen);
        if (file) Draw("M5,2 H16 L23,9 V22 H5 Z M16,2 V9 H23 M9,13 H18 M9,17 H16", pen);
        if (Cleanup == ProjectFileCleanup.None && Kind == ProjectFileKind.Image)
            Draw("M14,2 L25,8 V19 L14,24 L3,18 V7 Z M3,7 L14,13 L25,8 M14,13 V24", pen);
        if (Cleanup != ProjectFileCleanup.None)
        {
            var surface = TryFindResource("SurfaceBrush") as Brush ?? Brushes.DarkSlateGray;
            drawing.DrawRectangle(surface, null, new Rect(14,11,14,13));
            if (Cleanup == ProjectFileCleanup.Contents)
                Draw("M16,10 H22 L27,15 V23 H16 Z M22,10 V15 H27 M19,17 L24,21 M24,17 L19,21", pen);
            else Draw("M16,14 H27 M19,11 H24 M18,14 L19,23 H25 L26,14 M21,17 V21 M24,17 V21", pen);
        }
        drawing.Pop();
        void Draw(string geometry, Pen stroke) => drawing.DrawGeometry(null, stroke, Geometry.Parse(geometry));
    }
}
