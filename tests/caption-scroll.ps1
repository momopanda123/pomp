# Windows PowerShell: powershell -STA -File tests/caption-scroll.ps1 [-Interactive] [-Packages <NuGet cache>]
# Offscreen WPF layout. The document scrolls by the production VS formatter tag width, not a
# guessed amount of trailing whitespace. This does not launch or automate an installed IDE.
param([switch]$Interactive, [string]$Packages)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase, System.Xaml
$refs = @('PresentationFramework','PresentationCore','WindowsBase','System.Xaml')
if (!$Packages) {
    $Packages = @(("$PSScriptRoot/../.agents/nuget"), $env:NUGET_PACKAGES, ("$env:USERPROFILE/.nuget/packages")) |
        Where-Object { $_ -and (Test-Path "$_/microsoft.visualstudio.text.ui/15.8.525") } | Select-Object -First 1
}
if (!$Packages) { throw 'Restore the VS2017 project first or pass -Packages <restored NuGet cache>.' }
foreach ($name in 'Microsoft.VisualStudio.CoreUtility','Microsoft.VisualStudio.Text.Data','Microsoft.VisualStudio.Text.Logic','Microsoft.VisualStudio.Text.UI') {
    $path = (Resolve-Path "$Packages/$($name.ToLowerInvariant())/15.8.525/lib/net46/$name.dll").Path
    $null = [Reflection.Assembly]::LoadFrom($path)
    $refs += $path
}
$source = Get-Content -Raw -Encoding UTF8 (Join-Path $PSScriptRoot '../src/Pomp.VisualStudio/Editor/CaptionStrip.cs')
Add-Type -ReferencedAssemblies $refs -TypeDefinition ($source + @'
public static class CaptionSmoke {
    public static ScrollViewer Create(string text) {
        return new Pomp.VisualStudio.Editor.CaptionStrip(new Button { Content = "AI summary", Focusable = false }, text,
            delegate { throw new InvalidOperationException("Test must drive the document, not caption wheel panning."); });
    }
    public static SpaceNegotiatingAdornmentTag Place(FrameworkElement strip, double sourceRight, double controlsRight,
        double viewportRight, bool wrap, double height, out bool clipped) {
        var width = Pomp.VisualStudio.Editor.CaptionPlacement.Place(strip, sourceRight, controlsRight, viewportRight, wrap, 0, height, out clipped);
        return width > 0 ? Pomp.VisualStudio.Editor.CaptionPlacement.CreateSlot(width) : null;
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
        <TextBlock Name="Code" FontFamily="Consolas" Text="void LongestDeclaration(int first_argument, int second_argument, int final_argument);" />
        <Button Name="Live" Height="18" Content="+" />
      </Canvas>
    </StackPanel>
  </ScrollViewer>
</Grid>
'@
$root = [Windows.Markup.XamlReader]::Load([Xml.XmlNodeReader]::new($layout))
$doc = $root.FindName('Document'); $rows = $root.FindName('Rows'); $row = $root.FindName('Row')
$code = $root.FindName('Code'); $live = $root.FindName('Live')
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
function Position([bool]$wrap) {
    Layout
    $sourceRight = $code.ActualWidth
    [Windows.Controls.Canvas]::SetLeft($live, $sourceRight + 12)
    $controlsRight = [Windows.Controls.Canvas]::GetLeft($live) + $live.ActualWidth
    $clipped = $false
    $slot = [CaptionSmoke]::Place($strip,$sourceRight,$controlsRight,$doc.HorizontalOffset + $doc.ViewportWidth,$wrap,$h,[ref]$clipped)
    if ($wrap) {
        if ($null -ne $slot -or !$clipped) { throw 'A wrapped declaration must not reserve formatter width.' }
    } else {
        if (!$slot -or $slot.TextHeight -ne 0 -or $slot.TopSpace -ne 0 -or $slot.BottomSpace -ne 0 -or $slot.Baseline -ne 0 -or
            $slot.Affinity -ne 'Predecessor') { throw 'Expected a width-only slot attached to the preceding declaration at EOL/EOF.' }
        # Equivalent to one formatted line in the document: source glyphs + formatter reservation.
        $row.Width = $sourceRight + $slot.Width
        if ([Windows.Controls.Canvas]::GetLeft($strip) -le $controlsRight) { throw 'Live mark overlaps caption.' }
    }
    Layout
}
foreach ($zoom in 1,1.5) {
    $rows.LayoutTransform = [Windows.Media.ScaleTransform]::new($zoom,$zoom)
    foreach ($width in 450,220) {
        $root.Width = $width; $doc.ScrollToLeftEnd(); Layout
        Position $false
        if ([Windows.Controls.Canvas]::GetLeft($strip) * $zoom -lt $doc.ViewportWidth) { throw 'Fixture did not start with the caption outside the viewport.' }
        $doc.ScrollToRightEnd(); Layout
        $origin = $doc.HorizontalOffset
        # Relayout at the maximum, as VS does when the editor thumb moves. The slot must not chase the thumb.
        Position $false
        $last = $sentence.ContentEnd.GetCharacterRect([Windows.Documents.LogicalDirection]::Backward)
        $tail = $sentence.TranslatePoint([Windows.Point]::new($last.Right,0), $doc).X
        if ($origin -le 0 -or [Math]::Abs($doc.ScrollableWidth - $origin) -gt 1 -or $tail -le 0 -or $tail -gt $doc.ViewportWidth + 1 -or $strip.HorizontalOffset -ne 0) {
            throw "Parent scrollbar failed to reveal final character: tail=$tail, viewport=$($doc.ViewportWidth), offset=$origin, maximum=$($doc.ScrollableWidth)."
        }
        if ($rows.Children.Count -ne $n -or $row.ActualHeight -ne $h -or $code.Text -cne $before) { throw 'Source, row count or height changed.' }
    }
}
$doc.ScrollToLeftEnd(); Layout; Position $true
if ($strip.MaxWidth -ne 0) { throw 'Expected zero trailing space for the wrapped caption.' }
$reader = [CaptionSmoke]::Reader($strip)
$reader.Width = 160; $reader.Height = 60
$reader.Measure([Windows.Size]::new(160,60)); $reader.Arrange([Windows.Rect]::new(0,0,160,60)); $reader.UpdateLayout()
$reader.ScrollToBottom(); $reader.UpdateLayout(); $root.Dispatcher.Invoke([Action]{}, [Windows.Threading.DispatcherPriority]::ApplicationIdle)
if ($reader.Content.Text -cne $text -or $reader.Content.TextWrapping -ne 'Wrap' -or $reader.ScrollableHeight -le 0 -or
    $reader.VerticalOffset -ne $reader.ScrollableHeight) { throw 'Wrapped reader cannot reach the complete sentence.' }
'PASS: editor-coordinate tag width, document-scroll tail, live adjacency, resize, zoom, stable rows and wrapped reader.'
if ($Interactive) {
    $rows.LayoutTransform = [Windows.Media.ScaleTransform]::Identity; $root.Width = 450
    Position $false
    $window = [Windows.Window]::new(); $window.Title = 'Drag the document scrollbar to END-501.'; $window.Content = $root
    $window.SizeToContent = 'WidthAndHeight'; $null = $window.ShowDialog()
}
