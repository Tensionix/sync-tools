using Avalonia.Controls.Shapes;
using Avalonia.Media;

namespace AudionSyncTools;

public static partial class Icons
{
    public static Path Sign(string name) => Hairline.Sign(name);

    /// <summary>A brand mark in the 10 box: in its own colour, or in the ink of the text around it.</summary>
    public static Path? Mark(string name, bool colour = false)
    {
        if (!Brand.TryGetValue(name, out var brand)) return null;
        var geometry = Geometry.Parse(brand.Path);
        geometry.Transform = new ScaleTransform(10 / brand.Box, 10 / brand.Box);
        var path = new Path { Classes = { "iconfill" }, Data = geometry };
        if (colour && brand.Hex.Length > 0 && Color.TryParse(brand.Hex, out var ink)) path.Fill = new SolidColorBrush(ink);
        return path;
    }
}
