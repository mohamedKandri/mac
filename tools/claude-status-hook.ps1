# Claude Code hook: keeps one small status file per session for the MacShell island.
# Claude Code pipes each event to this script as JSON (settings.json, see install-claude-hook.ps1). It runs in the
# background (async), so it never slows Claude Code down, and it must never fail loudly: every error is swallowed.
#
# Writes %LOCALAPPDATA%\MacShell\claude\<session id>.json, read by Core/ClaudeStatus. Only a short excerpt is kept:
# the first line of the prompt, the first changed line of an edit and the first line of the final reply.
$ErrorActionPreference = 'Stop'
try {
    # Raw stdin as UTF-8: [Console]::InputEncoding throws when the hook runs without a console.
    $reader = New-Object IO.StreamReader([Console]::OpenStandardInput(), (New-Object Text.UTF8Encoding($false)))
    $in = $reader.ReadToEnd() | ConvertFrom-Json
    if ($in.session_id -notmatch '^[A-Za-z0-9_-]{1,80}$') { exit 0 }   # it becomes a file name

    $dir = Join-Path $env:LOCALAPPDATA 'MacShell\claude'
    [IO.Directory]::CreateDirectory($dir) | Out-Null
    $path = Join-Path $dir "$($in.session_id).json"
    $now = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
    $today = (Get-Date).ToString('yyyy-MM-dd')

    # The first non-empty line, cut to $max characters.
    function Excerpt([string]$text, [int]$max) {
        if (-not $text) { return '' }
        $line = ($text -split "`r?`n" | Where-Object { $_.Trim() } | Select-Object -First 1)
        if (-not $line) { return '' }
        $line = $line.Trim()
        if ($line.Length -gt $max) { $line = $line.Substring(0, $max - 1) + [char]0x2026 }
        return $line
    }

    $s = $null
    if (Test-Path -LiteralPath $path) {
        try { $s = [IO.File]::ReadAllText($path) | ConvertFrom-Json } catch { $s = $null }
    }
    if (-not $s) {
        $s = [pscustomobject]@{ state = 'working'; project = ''; task = ''; step = 0; file = ''; oldLine = ''; newLine = ''
            summary = ''; startedAt = $now; endedAt = 0; updatedAt = $now; jobs = 0; jobsDate = $today }
    }
    if ($in.cwd) { $s.project = Split-Path -Leaf $in.cwd }
    if ($s.jobsDate -ne $today) { $s.jobsDate = $today; $s.jobs = 0 }

    switch ($in.hook_event_name) {
        'UserPromptSubmit' {
            $s.state = 'working'; $s.step = 0; $s.file = ''; $s.oldLine = ''; $s.newLine = ''; $s.summary = ''
            $s.task = Excerpt $in.prompt 60
            $s.startedAt = $now; $s.endedAt = 0
            $s.jobs = [int]$s.jobs + 1
        }
        'PreToolUse' {
            if ($s.state -ne 'working') { $s.state = 'working'; $s.startedAt = $now; $s.endedAt = 0; $s.step = 0 }
            $step = 0
            switch -Regex ($in.tool_name) {
                '^(Edit|MultiEdit|Write|NotebookEdit)$' {
                    $step = 1
                    $p = $in.tool_input.file_path
                    if ($p) { $s.file = Split-Path -Leaf $p }
                    $s.oldLine = Excerpt $in.tool_input.old_string 60
                    $s.newLine = Excerpt $(if ($in.tool_input.new_string) { $in.tool_input.new_string } else { $in.tool_input.content }) 60
                }
                '^(Bash|PowerShell)$' {
                    if ($in.tool_input.command -match '(?i)\b(tests?|pytest|jest|vitest|mocha|rspec|dotnet (build|test|publish)|npm (run )?(build|test)|cargo (build|test)|go (build|test)|gradlew|mvn|msbuild|make)\b') { $step = 2 }
                }
            }
            if ($step -gt [int]$s.step) { $s.step = $step }   # the farthest step reached: the bars never go backwards
        }
        'Stop' {
            $s.state = 'done'; $s.endedAt = $now
            $s.summary = Excerpt ($in.last_assistant_message -replace '[*`#]', '') 120
        }
        'StopFailure' {
            $s.state = 'done'; $s.endedAt = $now
            $s.summary = 'Stopped by an error.'
        }
        'SessionEnd' {
            if ($s.state -eq 'working') { $s.state = 'ended'; $s.endedAt = $now }
        }
        default { exit 0 }
    }
    $s.updatedAt = $now

    # Write to a temporary name, then rename: MacShell never reads a half-written file.
    $temp = "$path.$PID.tmp"
    [IO.File]::WriteAllText($temp, ($s | ConvertTo-Json -Compress), (New-Object Text.UTF8Encoding($false)))
    Move-Item -LiteralPath $temp -Destination $path -Force
}
catch { }
exit 0
