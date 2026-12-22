Add-Type -AssemblyName PresentationCore,PresentationFramework,WindowsBase
$ErrorActionPreference = 'Stop'
$mark = [Windows.Markup.XamlReader]::Parse((Get-Content "$PSScriptRoot/Mark.xaml" -Raw))
$sizes = 16,20,24,32,40,48,64,96,128,256
$buffer = [IO.MemoryStream]::new()
$writer = [IO.BinaryWriter]::new($buffer)
$writer.Write([uint16]0)
$writer.Write([uint16]1)
$writer.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
foreach ($n in $sizes) {
    $visual = [Windows.Media.DrawingVisual]::new()
    $ctx = $visual.RenderOpen()
    $ctx.DrawImage($mark,[Windows.Rect]::new(0,0,$n,$n))
    $ctx.Close()
    $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new($n,$n,96,96,[Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $png = [IO.MemoryStream]::new()
    $encoder.Save($png)
    if ($n -eq 256) { [IO.File]::WriteAllBytes("$PSScriptRoot/NetMonitor.png",$png.ToArray()) }
    $writer.Write([byte]($n % 256))
    $writer.Write([byte]($n % 256))
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]32)
    $writer.Write([uint32]$png.Length)
    $writer.Write([uint32]$offset)
    $next = $buffer.Position
    $buffer.Position = $offset
    $writer.Write($png.ToArray())
    $offset += $png.Length
    $buffer.Position = $next
    $png.Dispose()
}
[IO.File]::WriteAllBytes("$PSScriptRoot/NetMonitor.ico",$buffer.ToArray())
$writer.Dispose()
