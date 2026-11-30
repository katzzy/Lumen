#requires -Version 7.2
$ErrorActionPreference = 'Stop'

if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') {
    throw 'Run this script with pwsh -STA.'
}

Add-Type -AssemblyName WindowsBase, PresentationCore, PresentationFramework
$project = Join-Path $PSScriptRoot '../src/Lumen'
[xml]$resources = [IO.File]::ReadAllText((Join-Path $project 'Theme/Palette.xaml'))
$namespaces = [Xml.XmlNamespaceManager]::new($resources.NameTable)
$namespaces.AddNamespace('wpf', 'http://schemas.microsoft.com/winfx/2006/xaml/presentation')
$namespaces.AddNamespace('x', 'http://schemas.microsoft.com/winfx/2006/xaml')
$mark = $resources.SelectSingleNode('//wpf:DrawingImage[@x:Key="LumenMark"]', $namespaces)
if ($null -eq $mark) { throw 'The LumenMark drawing is missing.' }
$mark.RemoveAttribute('Key', $namespaces.LookupNamespace('x'))
$source = [Windows.Markup.XamlReader]::Parse($mark.OuterXml)

$frames = foreach ($size in @(16, 20, 24, 32, 40, 48, 64, 96, 128, 256)) {
    $canvas = [Windows.Media.DrawingVisual]::new()
    $drawing = $canvas.RenderOpen()
    try {
        $inset = [Math]::Max(1, [Math]::Round($size / 16))
        $side = $size - 2 * $inset
        $drawing.DrawImage($source, [Windows.Rect]::new($inset, $inset, $side, $side))
    }
    finally { $drawing.Close() }

    $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new($size, $size, 96, 96, [Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($canvas)
    $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $png = [IO.MemoryStream]::new()
    try {
        $encoder.Save($png)
        [pscustomobject]@{ Size = $size; Bytes = $png.ToArray() }
    }
    finally { $png.Dispose() }
}

$icon = [IO.MemoryStream]::new()
$writer = [IO.BinaryWriter]::new($icon)
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$frames.Count)
    $offset = 6 + 16 * $frames.Count
    foreach ($frame in $frames) {
        $dimension = [byte]($frame.Size % 256)
        $writer.Write($dimension)
        $writer.Write($dimension)
        $writer.Write([byte]0)
        $writer.Write([byte]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$frame.Bytes.Length)
        $writer.Write([uint32]$offset)
        $offset += $frame.Bytes.Length
    }
    foreach ($frame in $frames) { $writer.Write([byte[]]$frame.Bytes) }
    [IO.File]::WriteAllBytes((Join-Path $project 'Assets/Lumen.ico'), $icon.ToArray())
}
finally { $writer.Dispose() }
