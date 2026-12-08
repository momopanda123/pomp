# Windows PowerShell: powershell -STA -File tests/caption-scroll.ps1 [-Interactive]
# Uses the production WPF caption control; no VS installation, extension build or model account needed.
param([switch]$Interactive)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase, System.Xaml
$source = Get-Content -Raw -Encoding UTF8 (Join-Path $PSScriptRoot '../src/Pomp.VisualStudio/Editor/CaptionStrip.cs')
Add-Type -ReferencedAssemblies PresentationFramework,PresentationCore,WindowsBase,System.Xaml -TypeDefinition ($source + @'
public static class CaptionSmoke {
    public static System.Windows.Controls.ScrollViewer Create(string sentence) {
        var button = new System.Windows.Controls.Button { Content = "AI", Focusable = false };
        return new Pomp.VisualStudio.Editor.CaptionStrip(button, sentence);
    }
}
'@)
[xml]$layout = @'
<Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" Title="Caption wheel smoke" Width="450" Height="190" WindowStartupLocation="CenterScreen">
  <ScrollViewer Name="Document" VerticalScrollBarVisibility="Visible" HorizontalScrollBarVisibility="Disabled">
    <StackPanel>
      <DockPanel Name="Row" Height="22">
        <TextBox Name="Code" DockPanel.Dock="Left" Width="145" Text="void Example()" />
      </DockPanel>
      <TextBlock Text="Next line: wheel here to scroll the document." />
      <Border Height="600" />
    </StackPanel>
  </ScrollViewer>
</Window>
'@
$window = [Windows.Markup.XamlReader]::Load([Xml.XmlNodeReader]::new($layout))
$row = $window.FindName('Row'); $code = $window.FindName('Code'); $doc = $window.FindName('Document')
$strip = [CaptionSmoke]::Create(('one long sentence ' * 36) + 'END-501.')
$null = $row.Children.Add($strip)
function Layout { $window.UpdateLayout(); $window.Dispatcher.Invoke([Action]{}, [Windows.Threading.DispatcherPriority]::ApplicationIdle) }
function Wheel($element, [int]$delta) {
    $eventArgs = [Windows.Input.MouseWheelEventArgs]::new([Windows.Input.Mouse]::PrimaryDevice, 0, $delta)
    $eventArgs.RoutedEvent = [Windows.Input.Mouse]::MouseWheelEvent
    $element.RaiseEvent($eventArgs); Layout
}
try {
    if ($Interactive) {
        $window.Add_ContentRendered({ $null = $code.Focus() })
        $null = $window.ShowDialog() # Wheel on the sentence to END-501, resize, then wheel on the next line.
    } else {
        $window.Show(); $null = $window.Activate(); $null = $code.Focus(); Layout
        $sentence = $strip.Content.Children[1]
        foreach ($width in 450,240) {
            $window.Width = $width; $strip.ScrollToLeftEnd(); Layout
            if ($strip.ScrollableWidth -le 0) { throw 'Expected a horizontally overflowing caption.' }
            for ($i = 0; $i -lt 400 -and $strip.HorizontalOffset -lt $strip.ScrollableWidth; $i++) { Wheel $sentence -120 }
            $tail = $sentence.TranslatePoint([Windows.Point]::new($sentence.ActualWidth, 0), $strip).X
            if ($strip.HorizontalOffset -ne $strip.ScrollableWidth -or $tail -gt $strip.ActualWidth + 1 -or $tail -le 0) { throw 'Sentence tail is not visible.' }
            Wheel $sentence 120
            if ($strip.HorizontalOffset -ge $strip.ScrollableWidth -or $doc.VerticalOffset -ne 0 -or $row.ActualHeight -ne 22 -or !$code.IsKeyboardFocused) { throw 'Reverse wheel, document position, line height or focus changed unexpectedly.' }
        }
        Wheel $row.Parent.Children[1] -120
        if ($doc.VerticalOffset -le 0) { throw 'Ordinary wheel outside the caption did not scroll the document.' }
        'PASS: tail, reverse scroll, resize, focus, row height and outside wheel.'
    }
} finally { $window.Close() }
