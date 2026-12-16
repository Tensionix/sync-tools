using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;

namespace AudionSyncTools;

/// <summary>The source SVGs have cut-outs. Their ink is a filled outline with the
/// button's existing stroke brush, including hover, checked and warning states.</summary>
internal static partial class Hairline
{
    static readonly Dictionary<string, Geometry> Cache = new();

    static Geometry Glyph(string name)
    {
        if (!Cache.TryGetValue(name, out var glyph))
            Cache[name] = glyph = Geometry.Parse(Data[name]);
        return glyph;
    }

    internal static Path Sign(string name, double opacity = 1)
    {
        var path = new Path { Tag = name, Classes = { "icon" }, Opacity = opacity };
        Attach(path);
        return path;
    }

    internal static void Attach(Path path)
    {
        if (path.Data != null || path.Tag is not string name || !path.Classes.Contains("icon")) return;
        path.Classes.Add("hairline");
        path.StrokeThickness = 0;
        path.Bind(Shape.FillProperty, path.GetObservable(Shape.StrokeProperty));
        path.Data = Glyph(name);
    }

    internal static async void Feedback(Button button, bool success)
    {
        var mark = Sign(success ? "check" : "alert");
        mark.Stroke = success ? Brushes.MediumSeaGreen : Brushes.DarkOrange;
        button.Content = mark;
        await Task.Delay(1100);
        if (ReferenceEquals(button.Content, mark))
            button.Content = Sign(button.Name == "PathPaste" ? "clipboard-paste" : "copy");
    }
}
