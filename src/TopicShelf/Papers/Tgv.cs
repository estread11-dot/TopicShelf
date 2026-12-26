using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Xml;
using System.Xml.Linq;

namespace TopicShelf.Papers;

/// <summary>Рисунок узора и лист, на котором он нарисован. Листы ложатся рядом, как плитка.</summary>
public sealed record PatternDrawing(Drawing Drawing, Rect Page);

/// <summary>Читает узоры Telegram в формате TGV: это сжатый SVG, в котором разрешены только простые фигуры.</summary>
public static partial class Tgv
{
    /// <summary>Настоящие узоры весят до пары мегабайт. Больше — это уже не узор.</summary>
    private const int Largest = 24 << 20;

    public static bool IsPacked(ReadOnlySpan<byte> data) => data is [0x1F, 0x8B, ..];

    /// <summary>Null, если это не узор или он испорчен.</summary>
    public static PatternDrawing? Read(byte[] data)
    {
        try
        {
            using var packed = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
            using var plain = new MemoryStream();
            var buffer = new byte[81920];
            while (packed.Read(buffer) is var read and > 0)
            {
                plain.Write(buffer, 0, read);
                if (plain.Length > Largest) return null;
            }
            plain.Position = 0;
            // Файл приходит извне, поэтому никаких внешних ссылок и вложенных определений.
            using var reader = XmlReader.Create(plain, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            return new Sheet(XDocument.Load(reader).Root!).Draw();
        }
        catch (Exception e) when (e is InvalidDataException or XmlException or FormatException or InvalidOperationException or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    private sealed partial class Sheet(XElement root)
    {
        private readonly Dictionary<string, Dictionary<string, string>> classes = [];

        public PatternDrawing? Draw()
        {
            foreach (var sheet in root.Descendants().Where(item => item.Name.LocalName == "style"))
                foreach (Match rule in Rule().Matches(sheet.Value))
                    foreach (var name in rule.Groups[1].Value.Split(','))
                        classes[name.Trim().TrimStart('.')] = Declarations(rule.Groups[2].Value);

            var page = Numbers(root.Attribute("viewBox")?.Value ?? "") is [var x, var y, var width, var height]
                ? new Rect(x, y, width, height)
                : new Rect(0, 0, Number(root.Attribute("width")?.Value, 0), Number(root.Attribute("height")?.Value, 0));
            if (page.Width < 1 || page.Height < 1) return null;
            var picture = new DrawingGroup { ClipGeometry = new RectangleGeometry(page) };
            Add(picture, root, []);
            picture.Freeze();
            return new PatternDrawing(picture, page);
        }

        private void Add(DrawingGroup place, XElement parent, Dictionary<string, string> inherited)
        {
            foreach (var item in parent.Elements())
            {
                var name = item.Name.LocalName;
                if (name is "defs" or "style" or "title" or "desc" or "metadata") continue;
                var own = StyleOf(item);
                if (own.GetValueOrDefault("display") == "none") continue;
                var target = place;
                var transform = TransformOf(item.Attribute("transform")?.Value);
                var opacity = Number(own.GetValueOrDefault("opacity"), 1);
                if (transform is not null || opacity < 1)
                {
                    target = new DrawingGroup { Transform = transform, Opacity = Math.Clamp(opacity, 0, 1) };
                    place.Children.Add(target);
                }
                var style = new Dictionary<string, string>(inherited);
                foreach (var (key, value) in own) style[key] = value;
                if (name is "g" or "svg") Add(target, item, style);
                else if (ShapeOf(name, item, style) is { } shape) Paint(target, shape, style);
            }
        }

        private static void Paint(DrawingGroup place, Geometry shape, Dictionary<string, string> style)
        {
            var fill = BrushOf(style.GetValueOrDefault("fill", "black"), style.GetValueOrDefault("fill-opacity"));
            var stroke = BrushOf(style.GetValueOrDefault("stroke", "none"), style.GetValueOrDefault("stroke-opacity"));
            var cap = style.GetValueOrDefault("stroke-linecap") switch { "round" => PenLineCap.Round, "square" => PenLineCap.Square, _ => PenLineCap.Flat };
            var pen = stroke is null ? null : new Pen(stroke, Number(style.GetValueOrDefault("stroke-width"), 1))
            {
                StartLineCap = cap, EndLineCap = cap,
                LineJoin = style.GetValueOrDefault("stroke-linejoin") switch { "round" => PenLineJoin.Round, "bevel" => PenLineJoin.Bevel, _ => PenLineJoin.Miter },
                MiterLimit = Math.Max(1, Number(style.GetValueOrDefault("stroke-miterlimit"), 4)),
            };
            if (fill is not null || pen is not null) place.Children.Add(new GeometryDrawing(fill, pen, shape));
        }

        private static SolidColorBrush? BrushOf(string color, string? opacity)
        {
            if (color is "none" or "transparent" || color.StartsWith("url", StringComparison.Ordinal)) return null;
            var shade = Colors.Black;
            if (color.StartsWith("rgb", StringComparison.Ordinal) && Numbers(color) is [var red, var green, var blue, ..])
                shade = Color.FromRgb((byte)Math.Clamp(red, 0, 255), (byte)Math.Clamp(green, 0, 255), (byte)Math.Clamp(blue, 0, 255));
            else if (color != "currentColor")
                shade = (Color)ColorConverter.ConvertFromString(color);
            return new SolidColorBrush(shade) { Opacity = Math.Clamp(Number(opacity, 1), 0, 1) };
        }

        private static Geometry? ShapeOf(string name, XElement item, Dictionary<string, string> style)
        {
            double At(string attribute) => Number(item.Attribute(attribute)?.Value, 0);
            var crossed = style.GetValueOrDefault("fill-rule") == "evenodd";
            switch (name)
            {
                case "path":
                    // Запись путей у SVG и у Windows общая, надо только сказать, как закрашивать пересечения.
                    return item.Attribute("d")?.Value is { Length: > 0 } figures ? Geometry.Parse((crossed ? "F0 " : "F1 ") + figures) : null;
                case "rect":
                    var (rx, ry) = (At("rx"), At("ry"));
                    return new RectangleGeometry(new Rect(At("x"), At("y"), At("width"), At("height")), rx > 0 ? rx : ry, ry > 0 ? ry : rx);
                case "circle":
                    return new EllipseGeometry(new Point(At("cx"), At("cy")), At("r"), At("r"));
                case "ellipse":
                    return new EllipseGeometry(new Point(At("cx"), At("cy")), At("rx"), At("ry"));
                case "line":
                    return new LineGeometry(new Point(At("x1"), At("y1")), new Point(At("x2"), At("y2")));
                case "polyline" or "polygon":
                    var points = Numbers(item.Attribute("points")?.Value ?? "").Chunk(2).Where(pair => pair.Length == 2).Select(pair => new Point(pair[0], pair[1])).ToList();
                    return points.Count < 2 ? null : new PathGeometry([new PathFigure(points[0], [new PolyLineSegment(points.Skip(1), true)], name == "polygon")])
                    {
                        FillRule = crossed ? FillRule.EvenOdd : FillRule.Nonzero,
                    };
                default:
                    return null;
            }
        }

        private static MatrixTransform? TransformOf(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var matrix = Matrix.Identity;
            foreach (Match step in Step().Matches(text))
            {
                var next = Matrix.Identity;
                switch (step.Groups[1].Value, Numbers(step.Groups[2].Value))
                {
                    case ("translate", [var x, .. var y]):
                        next.Translate(x, y.FirstOrDefault());
                        break;
                    case ("scale", [var x, .. var y]):
                        next.Scale(x, y.Length > 0 ? y[0] : x);
                        break;
                    case ("rotate", [var angle, var x, var y]):
                        next.RotateAt(angle, x, y);
                        break;
                    case ("rotate", [var angle]):
                        next.Rotate(angle);
                        break;
                    case ("skewX", [var angle]):
                        next.Skew(angle, 0);
                        break;
                    case ("skewY", [var angle]):
                        next.Skew(0, angle);
                        break;
                    case ("matrix", [var a, var b, var c, var d, var e, var f]):
                        next = new Matrix(a, b, c, d, e, f);
                        break;
                }
                matrix.Prepend(next);
            }
            return new MatrixTransform(matrix);
        }

        /// <summary>Свойства самой фигуры: сначала записанные прямо в ней, поверх них из таблицы стилей и из style.</summary>
        private Dictionary<string, string> StyleOf(XElement item)
        {
            var style = item.Attributes().Where(attribute => attribute.Name.LocalName is not ("style" or "class" or "d" or "transform" or "points"))
                .GroupBy(attribute => attribute.Name.LocalName).ToDictionary(group => group.Key, group => group.Last().Value.Trim());
            foreach (var name in (item.Attribute("class")?.Value ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
                foreach (var (key, value) in classes.GetValueOrDefault(name) ?? []) style[key] = value;
            foreach (var (key, value) in Declarations(item.Attribute("style")?.Value ?? "")) style[key] = value;
            return style;
        }

        private static Dictionary<string, string> Declarations(string text) => text.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split(':', 2)).Where(pair => pair.Length == 2).GroupBy(pair => pair[0].Trim()).ToDictionary(group => group.Key, group => group.Last()[1].Trim());

        private static double Number(string? text, double otherwise) =>
            text is not null && Figure().Match(text) is { Success: true } match ? double.Parse(match.Value, CultureInfo.InvariantCulture) : otherwise;

        private static double[] Numbers(string text) => [.. Figure().Matches(text).Select(match => double.Parse(match.Value, CultureInfo.InvariantCulture))];

        [GeneratedRegex(@"[-+]?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?")]
        private static partial Regex Figure();

        [GeneratedRegex(@"([^{}]+)\{([^}]*)\}")]
        private static partial Regex Rule();

        [GeneratedRegex(@"(\w+)\s*\(([^)]*)\)")]
        private static partial Regex Step();
    }
}
