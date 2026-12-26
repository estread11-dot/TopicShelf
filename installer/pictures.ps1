# Рисует картинки установщика из значка и собственного узора программы. Нужен только тогда, когда они изменились.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase

$source = Join-Path $PSScriptRoot '..\src\TopicShelf'
$folder = New-Item -ItemType Directory -Force (Join-Path $PSScriptRoot 'pictures')

function Read-Xaml([string]$path) {
    $stream = [IO.File]::OpenRead((Join-Path $source $path))
    try { [Windows.Markup.XamlReader]::Load($stream) } finally { $stream.Dispose() }
}

function New-Color([string]$text) { [Windows.Media.ColorConverter]::ConvertFromString($text) }

function Save-Picture([string]$name, [int]$width, [int]$height, [scriptblock]$draw) {
    $visual = New-Object Windows.Media.DrawingVisual
    $stage = $visual.RenderOpen()
    & $draw $stage $width $height
    $stage.Close()
    $raster = New-Object Windows.Media.Imaging.RenderTargetBitmap $width, $height, 96, 96, ([Windows.Media.PixelFormats]::Pbgra32)
    $raster.Render($visual)
    $encoder = New-Object Windows.Media.Imaging.PngBitmapEncoder
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($raster))
    $file = [IO.File]::Create((Join-Path $folder $name))
    try { $encoder.Save($file) } finally { $file.Dispose() }
}

$logo = (Read-Xaml 'Ui\Logo.xaml')['Logo']
$doodles = (Read-Xaml 'Papers\Doodles.xaml')['Doodles']

$side = {
    param($stage, $width, $height)
    $sheet = New-Object Windows.Rect 0, 0, $width, $height
    $stops = New-Object Windows.Media.GradientStopCollection
    $stops.Add((New-Object Windows.Media.GradientStop (New-Color '#A9D6F0'), 0))
    $stops.Add((New-Object Windows.Media.GradientStop (New-Color '#BFE1F3'), 0.5))
    $stops.Add((New-Object Windows.Media.GradientStop (New-Color '#C8E6E2'), 1))
    $stage.DrawRectangle((New-Object Windows.Media.LinearGradientBrush $stops, (New-Object Windows.Point 0, 0), (New-Object Windows.Point 1, 1)), $null, $sheet)

    $pen = New-Object Windows.Media.Pen (New-Object Windows.Media.SolidColorBrush (New-Color '#8CFFFFFF')), 2
    $pen.StartLineCap = $pen.EndLineCap = 'Round'
    $pen.LineJoin = 'Round'
    $scale = $width / 215
    $stage.PushClip((New-Object Windows.Media.RectangleGeometry $sheet))
    $stage.PushTransform((New-Object Windows.Media.ScaleTransform $scale, $scale))
    foreach ($down in 0, 300) {
        $stage.PushTransform((New-Object Windows.Media.TranslateTransform -28, $down))
        $stage.DrawGeometry($null, $pen, $doodles)
        $stage.Pop()
    }
    $stage.Pop()
    $stage.Pop()

    $size = $width * 0.56
    $stage.DrawImage($logo, (New-Object Windows.Rect (($width - $size) / 2), ($height * 0.33 - $size / 2), $size, $size))
}
foreach ($size in @(164, 314), @(246, 459), @(328, 604), @(410, 797)) { Save-Picture "side-$($size[0]).png" $size[0] $size[1] $side }

$corner = {
    param($stage, $width, $height)
    # Поля нужны, чтобы значок не прилипал к углу окна.
    $edge = $width * 0.12
    $stage.DrawImage($logo, (New-Object Windows.Rect $edge, $edge, ($width - 2 * $edge), ($height - 2 * $edge)))
}
foreach ($size in 55, 83, 110, 138) { Save-Picture "corner-$size.png" $size $size $corner }
