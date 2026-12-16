# Windows PowerShell: powershell -STA -File tests/caption-scroll.ps1 [-Interactive]
# Offscreen WPF: only the clipped caption scrolls. The editor row gets no additional width.
param([switch]$Interactive)
$ErrorActionPreference = 'Stop'
$refs = @('PresentationFramework','PresentationCore','WindowsBase','System.Xaml')
Add-Type -AssemblyName $refs
$source = Get-Content -Raw -Encoding UTF8 (Join-Path $PSScriptRoot '../src/Pomp.VisualStudio/Editor/CaptionStrip.cs')
Add-Type -ReferencedAssemblies $refs -TypeDefinition ($source + @'
public static class CaptionSmoke {
    public static ScrollViewer Create(string text) {
        return new Pomp.VisualStudio.Editor.CaptionStrip(new Button { Content = "AI summary", Focusable = false, IsTabStop = false }, text);
    }
    public static bool Place(FrameworkElement strip, double controlsRight, double viewportRight, double height) {
        bool clipped;
        Pomp.VisualStudio.Editor.CaptionPlacement.Place(strip, controlsRight, viewportRight, 0, height, out clipped);
        return clipped;
    }
    public static bool Wheel(ScrollViewer strip, int delta) {
        var args = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = UIElement.MouseWheelEvent };
        strip.RaiseEvent(args);
        return args.Handled;
    }
    public static ScrollViewer Reader(ScrollViewer strip) { return ((Pomp.VisualStudio.Editor.CaptionStrip)strip).Reader(); }
}
'@)
[xml]$layout = @'
<Grid xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" Width="450" Height="130">
  <ScrollViewer Name="Document" HorizontalScrollBarVisibility="Auto" VerticalScrollBarVisibility="Disabled" CanContentScroll="False">
    <StackPanel Name="Rows">
      <TextBlock Height="22" Text="// another line" />
      <Canvas Name="Row" Height="22">
        <TextBox Name="Code" FontFamily="Consolas" Text="void F()" BorderThickness="0" />
        <Button Name="Live" Height="18" Width="18" Content="+" />
      </Canvas>
    </StackPanel>
  </ScrollViewer>
</Grid>
'@
$root = [Windows.Markup.XamlReader]::Load([Xml.XmlNodeReader]::new($layout))
$doc = $root.FindName('Document'); $rows = $root.FindName('Rows'); $row = $root.FindName('Row')
$code = $root.FindName('Code'); $live = $root.FindName('Live')
$code.Select(5,1)
$before = $code.Text; $n = $rows.Children.Count; $h = $row.Height
$text = ('A long explanation of the declaration. ' * 16) + 'END-501.'
$strip = [CaptionSmoke]::Create($text); $null = $row.Children.Add($strip)
$sentence = $strip.Content.Children[1]
function Layout {
    $size = [Windows.Size]::new($root.Width,$root.Height)
    $root.Measure($size); $root.Arrange([Windows.Rect]::new($size)); $root.UpdateLayout()
    $root.Dispatcher.Invoke([Action]{}, [Windows.Threading.DispatcherPriority]::ApplicationIdle)
    $root.UpdateLayout()
}
function Position([double]$zoom) {
    $rows.LayoutTransform = [Windows.Media.ScaleTransform]::new($zoom,$zoom)
    Layout
    [Windows.Controls.Canvas]::SetLeft($live, $code.ActualWidth + 12)
    $controlsRight = [Windows.Controls.Canvas]::GetLeft($live) + $live.ActualWidth
    $right = ($doc.HorizontalOffset + $doc.ViewportWidth) / $zoom
    if (![CaptionSmoke]::Place($strip,$controlsRight,$right,$h)) { throw 'Expected a clipped long caption.' }
    Layout
    $left = [Windows.Controls.Canvas]::GetLeft($strip)
    if ($left -le $controlsRight -or $strip.MaxWidth -ne [Math]::Max(0.0,$right - $left)) { throw 'Caption overlaps the Live mark or exceeds the viewport.' }
}
foreach ($zoom in 1,1.5) {
    foreach ($width in 450,220) {
        $root.Width = $width; Position $zoom
        $strip.ScrollToLeftEnd(); Layout
        if ($strip.Focusable -or $strip.IsTabStop -or $strip.ScrollableWidth -le 0) { throw 'The clipped caption must pan without taking focus.' }
        if (![CaptionSmoke]::Wheel($strip,-120)) { throw 'Caption did not consume the wheel.' }
        Layout
        if ($strip.HorizontalOffset -le 0) { throw 'Wheel did not scroll the caption.' }
        $strip.ScrollToRightEnd(); Layout
        $last = $sentence.ContentEnd.GetCharacterRect([Windows.Documents.LogicalDirection]::Backward)
        $tail = $sentence.TranslatePoint([Windows.Point]::new($last.Right,0), $strip).X
        if ($tail -le 0 -or $tail -gt $strip.ViewportWidth + 1) { throw 'Local pan did not reveal the last character.' }
        if ($doc.HorizontalOffset -ne 0 -or $doc.ScrollableWidth -gt 0 -or $rows.Children.Count -ne $n -or $row.ActualHeight -ne $h -or
            $code.Text -cne $before -or $code.SelectionStart -ne 5 -or $code.SelectedText -cne 'F') { throw 'Caption changed document geometry, source or selection.' }
    }
}
$root.Width = 70; Position 1
if ($strip.MaxWidth -ne 0) { throw 'Offscreen caption must not reserve space.' }
$reader = [CaptionSmoke]::Reader($strip)
$reader.Width = 160; $reader.Height = 60
$reader.Measure([Windows.Size]::new(160,60)); $reader.Arrange([Windows.Rect]::new(0,0,160,60)); $reader.UpdateLayout()
$reader.ScrollToBottom(); $reader.UpdateLayout(); $root.Dispatcher.Invoke([Action]{}, [Windows.Threading.DispatcherPriority]::ApplicationIdle)
if ($reader.Content.Text -cne $text -or $reader.Content.TextWrapping -ne 'Wrap' -or $reader.ScrollableHeight -le 0 -or
    $reader.VerticalOffset -ne $reader.ScrollableHeight) { throw 'Wrapped reader cannot reach the complete sentence.' }
'PASS: overlay wheel pan and tail, stable document extent and selection, Live adjacency, resize, zoom and full reader.'
if ($Interactive) {
    $root.Width = 450; Position 1; $strip.ScrollToLeftEnd()
    $window = [Windows.Window]::new(); $window.Title = 'Wheel over the caption or click to read END-501.'; $window.Content = $root
    $window.SizeToContent = 'WidthAndHeight'; $null = $window.ShowDialog()
}
