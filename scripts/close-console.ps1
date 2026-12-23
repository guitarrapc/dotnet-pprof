# close-console.ps1 <directory of ExitCheck> <log> <configuration>: runs the exit check in a console window of its own and
# closes the window once it records, as a user does with the X (CTRL_CLOSE_EVENT, .NET's SIGHUP). For smoke.sh on Windows.
param([string]$Directory, [string]$Log, [string]$Configuration)
$ErrorActionPreference = 'Stop'
# conhost, not the Windows Terminal: its window belongs to the process. cmd only redirects the output.
$run = "/c dotnet bin\$Configuration\net10.0\ExitCheck.dll plain > `"$Log`" 2>&1"
$window = Start-Process conhost.exe -ArgumentList "cmd.exe $run" -WorkingDirectory $Directory -PassThru
$check = $null
for ($i = 0; $i -lt 60; $i++) {
    Start-Sleep -Milliseconds 500
    if ((Test-Path $Log) -and (Select-String -Path $Log -Pattern 'ready' -Quiet)) { break }
}
$check = Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" | Where-Object CommandLine -Match 'ExitCheck\.dll'
if (-not $check) { Write-Error 'the exit check does not run' }

Add-Type -Namespace Native -Name Window -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
public static extern System.IntPtr FindWindowEx(System.IntPtr parent, System.IntPtr after, string name, string title);
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern uint GetWindowThreadProcessId(System.IntPtr window, out uint process);
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern bool PostMessage(System.IntPtr window, uint message, System.IntPtr w, System.IntPtr l);
'@
# The console window reports the process that it was made for, not conhost.
$shell = (Get-CimInstance Win32_Process -Filter "ProcessId=$($check.ProcessId)").ParentProcessId
# ([NullString]: PowerShell passes $null as an empty title, which no window has.)
$handle = [IntPtr]::Zero
$closed = $false
while (($handle = [Native.Window]::FindWindowEx([IntPtr]::Zero, $handle, 'ConsoleWindowClass', [NullString]::Value)) -ne [IntPtr]::Zero) {
    $owner = [uint32]0
    [void][Native.Window]::GetWindowThreadProcessId($handle, [ref]$owner)
    if ($owner -in $window.Id, $shell, $check.ProcessId) { $closed = [Native.Window]::PostMessage($handle, 0x10, [IntPtr]::Zero, [IntPtr]::Zero) } # WM_CLOSE
}
if (-not $closed) { Stop-Process -Id $check.ProcessId; Write-Error 'the console window is not found' }
Wait-Process -Id $check.ProcessId -Timeout 30 -ErrorAction SilentlyContinue
if (Get-Process -Id $check.ProcessId -ErrorAction SilentlyContinue) { Stop-Process -Id $check.ProcessId; Write-Error 'the process did not end' }
