# Windows PowerShell 5.1, interactive desktop. Use only a disposable Experimental VS instance.
# 1. node tests/inline-editor-model.mjs
# 2. Add http://127.0.0.1:43127/v1 as a local model, select editor-fixture as the inline model,
#    enable POMP automatic completions, disable other AI completion extensions and automatic captions.
# 3. Open a saved disposable solution in its own directory below %TEMP%, and start POMP there.
#    With that instance the only running DTE of its version:
#    powershell -STA -File tests/inline-editor.ps1 -ProgId VisualStudio.DTE.17.0 -TitleFragment MyDisposableSolution
# This opens a disposable C++ document, sends real keyboard input and checks the VS text model and model traffic.
param([Parameter(Mandatory)][string]$ProgId, [Parameter(Mandatory)][string]$TitleFragment, [int]$Port = 43127, [switch]$InspectLayout)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type @'
using System; using System.Runtime.InteropServices;
public static class InlineEditorWindow {
 [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
 [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int process);
}
'@
$dte = [Runtime.InteropServices.Marshal]::GetActiveObject($ProgId)
if (!$TitleFragment.Trim() -or !$dte.MainWindow.Caption.Contains($TitleFragment)) { throw 'DTE does not match the requested disposable VS window.' }
$dtePid = 0
$null = [InlineEditorWindow]::GetWindowThreadProcessId($dte.MainWindow.HWnd, [ref]$dtePid)
$base = "http://127.0.0.1:$Port"
function State { Invoke-RestMethod "$base/state" }
function Mode($name) { $null = Invoke-RestMethod -Method Post "$base/$name" }
function Await($message, [scriptblock]$test) {
    $time = [Diagnostics.Stopwatch]::StartNew()
    while (!(& $test)) { if ($time.Elapsed.TotalSeconds -gt 5) { throw $message }; Start-Sleep -Milliseconds 60 }
}
$solution = $dte.Solution.FullName
if (!$solution -or ![IO.File]::Exists($solution)) { throw 'Open a saved disposable solution under %TEMP% first.' }
$workspace = [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($solution))
$temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
if (!$workspace.StartsWith($temp, [StringComparison]::OrdinalIgnoreCase)) { throw 'Refusing to write outside a disposable %TEMP% workspace.' }
$path = Join-Path $workspace ("pomp-inline-" + [guid]::NewGuid() + '.cpp')
$head = "// POMP_INLINE_EDITOR_TEST`r`n// BEFORE "
$rest = "`r`n// NEXT_SOURCE();`r`n"
$tail = ' AFTER' + $rest
$original = $head + $tail
function Text { $doc.Object('TextDocument').StartPoint.CreateEditPoint().GetText($doc.Object('TextDocument').EndPoint) }
function CheckText([string]$expected, [string]$message) {
    if ((Text) -cne $expected) { throw "Unexpected editor contents: $message" }
}
function Keys([string]$keys) {
    $front = 0
    $null = [InlineEditorWindow]::GetWindowThreadProcessId([InlineEditorWindow]::GetForegroundWindow(), [ref]$front)
    if ($front -ne $dtePid -or $dte.ActiveDocument.FullName -ne $path) { throw 'Focus left the test editor; refusing to send keys.' }
    [Windows.Forms.SendKeys]::SendWait($keys)
}
function AtEnd { $doc.Selection.MoveToLineAndOffset(2, 1); $doc.Selection.EndOfLine() }
$doc = $null
try {
    Mode 'resume'
    [IO.File]::WriteAllText($path, $original)
    $window = $dte.ItemOperations.OpenFile($path); $window.Activate()
    $doc = $dte.ActiveDocument
    if ($doc.FullName -ne $path) { throw 'The fixture is not the active document.' }
    $shell = New-Object -ComObject WScript.Shell
    if (!$shell.AppActivate($dtePid)) { throw 'Cannot activate the disposable VS instance.' }
    Start-Sleep -Milliseconds 250
    $doc.Selection.MoveToLineAndOffset(2, 11)
    $count = (State).requests
    Keys 'x'
    Start-Sleep -Milliseconds 800
    if ((State).requests -ne $count) { throw 'Typing before existing code still sent a request.' }
    CheckText ($head+'x'+$tail) 'suppressed completion changed source'

    AtEnd
    $prefix = $head+'x AFTERe'
    Keys 'e{ESC}'
    Start-Sleep -Milliseconds 800
    if ((State).requests -ne $count) { throw 'Escape during debounce still sent a request.' }
    CheckText ($prefix+$rest) 'Escape changed source'

    Mode 'hold'
    $state = State; Keys 'y'
    Await 'Typing did not reach the model.' { (State).requests -gt $state.requests }
    Keys '{ESC}'
    Await 'Escape did not cancel the in-flight provider call.' { (State).cancelled -gt $state.cancelled }
    $state = State; Keys 'z'
    Await 'Typing after Escape did not request again.' { (State).requests -gt $state.requests }
    Keys '+{LEFT}'
    Await 'Selecting existing text did not cancel the provider call.' { (State).cancelled -gt $state.cancelled }
    $prefix += 'yz'
    CheckText ($prefix+$rest) 'preview or selection modified the document'

    Mode 'resume'; AtEnd
    $state = State; Keys 'q'; $prefix += 'q'
    Await 'No response to end-of-line typing.' { (State).finished -gt $state.finished }
    Start-Sleep -Milliseconds 600 # let the engine deliver and VS format the tag
    CheckText ($prefix+$rest) 'visible ghost modified buffer/line count'
    if ($InspectLayout) {
        $answer = Read-Host 'Inspect VS before switching focus: are alpha beta, // GHOST_TAIL and // NEXT_SOURCE(); all visible without overlap? [y/N]'
        if ($answer -ne 'y') { throw 'Ghost layout not confirmed.' }
        $window.Activate(); $null = $shell.AppActivate($dtePid); Start-Sleep -Milliseconds 200
        # Inspecting via the console lost editor focus and legitimately dismissed that ghost. Generate a fresh one.
        $state = State; Keys 'q'; $prefix += 'q'
        Await 'Focus recovery did not request again.' { (State).finished -gt $state.finished }; Start-Sleep -Milliseconds 600
    }
    $count = (State).requests
    Keys '^{RIGHT}'
    CheckText ($prefix+'alpha'+$rest) 'Ctrl+Right must insert only the first word'
    Keys '{TAB}'
    CheckText ($prefix+"alpha beta`r`n// GHOST_TAIL"+$rest) 'Tab must insert only the remainder and preserve the original suffix and CRLF'
    Keys '^z'; CheckText ($prefix+'alpha'+$rest) 'undo of the remainder'
    Keys '^z'; CheckText ($prefix+$rest) 'undo of the first word'
    Keys '{BACKSPACE}'; CheckText ($prefix.Substring(0,$prefix.Length-1)+$rest) 'backspace'
    Keys '^z'; CheckText ($prefix+$rest) 'undo of deletion'
    Start-Sleep -Milliseconds 800
    if ((State).requests -ne $count) { throw 'Accept, deletion, or Undo requested a new suggestion.' }
    Keys '^y'; CheckText ($prefix.Substring(0,$prefix.Length-1)+$rest) 'redo of deletion'
    Keys '^z'; CheckText ($prefix+$rest) 'second undo of deletion'

    # Only auto-closed delimiters remain to the right. The fixture's second line must not be offered.
    $doc.Selection.MoveToLineAndOffset(3, ('// NEXT_SOURCE('.Length + 1))
    $state = State; Keys 'm'
    Await 'No response before closing delimiters.' { (State).finished -gt $state.finished }
    Start-Sleep -Milliseconds 600
    $count = (State).requests
    Keys 'alpha beta'
    CheckText ($prefix+"`r`n// NEXT_SOURCE(malpha beta);`r`n") 'type-through changed surrounding text'
    Start-Sleep -Milliseconds 800
    if ((State).requests -ne $count) { throw 'Typing through the last ghost character requested another suggestion.' }
    $state = State; Keys 'q'
    Await 'Ordinary typing did not resume after type-through.' { (State).finished -gt $state.finished }
    Start-Sleep -Milliseconds 600
    Keys '{TAB}'
    CheckText ($prefix+"`r`n// NEXT_SOURCE(malpha betaqalpha beta);`r`n") 'mid-line Tab must preserve delimiters and omit the second line'
    'PASS: suffix suppression, cancellation, multiline and single-line acceptance, undo, and type-through.'
} finally {
    if ($doc) { $doc.Close(2) } # vsSaveChangesNo
    if ([IO.File]::Exists($path)) { [IO.File]::Delete($path) }
    Mode 'resume'
}
