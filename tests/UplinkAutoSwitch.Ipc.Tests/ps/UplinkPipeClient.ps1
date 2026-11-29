# UplinkAutoSwitch control channel: client functions for Windows PowerShell 5.1.
#
# Dot-source this file or copy the functions: they depend only on each other, define nothing
# else and run nothing when loaded. They work under Set-StrictMode -Version Latest and with any
# $ErrorActionPreference. Pure ASCII.
#
#   $session = Open-UplinkSession -PipeName 'UplinkAutoSwitch' -TimeoutSeconds 5
#   if ($session.Status -ne 'ok') { ... }      # 'not-running', 'timeout', 'access-denied', 'error'
#   $answer = Invoke-UplinkRequest -Session $session -Command 'shutdown-prepare' -TimeoutSeconds 60 `
#       -Progress { param($seconds) Write-Host ('still waiting, ' + $seconds + ' s') }
#   if ($answer.Ok) { ... } else { ... $answer.Status ... $answer.Code ... $answer.Message ... }
#   Close-UplinkSession -Session $session
#
# The protocol is one JSON object per line, UTF-8 without byte order mark (DESIGN.md, section 7).
# The connection is the session: what a request asked the service to hold lasts while the
# connection stays open, and ends when it is closed or the process exits.

# The exception a .NET call really threw: PowerShell wraps it once or twice.
function Get-UplinkBaseException {
    param([Parameter(Mandatory = $true)]$ErrorRecord)
    $exception = $ErrorRecord.Exception
    while ($null -ne $exception.InnerException -and (
            $exception -is [System.Management.Automation.MethodInvocationException] -or
            $exception -is [System.AggregateException] -or
            $exception -is [System.Reflection.TargetInvocationException])) {
        $exception = $exception.InnerException
    }
    return $exception
}

# $true when a pipe with that name exists, $false when none does, $null when that cannot be told.
# It lists the pipe names without opening the pipe: Test-Path and [IO.File]::Exists would open
# a connection, which the service would see come and go.
function Test-UplinkPipe {
    param([Parameter(Mandatory = $true)][string]$PipeName)
    if ($PipeName.IndexOfAny([char[]]'*?') -ge 0) {
        return $null
    }
    try {
        $found = $false
        foreach ($path in [System.IO.Directory]::GetFiles('\\.\pipe\', $PipeName)) {
            if ([string]::Equals([System.IO.Path]::GetFileName($path), $PipeName, [System.StringComparison]::OrdinalIgnoreCase)) {
                $found = $true
            }
        }
        return $found
    }
    catch {
        return $null
    }
}

# Connects to the service. Always returns a session object; look at its Status:
#   ok             connected
#   not-running    no pipe with that name: the service is not running (told at once, no waiting)
#   timeout        the pipe exists but no connection became free within TimeoutSeconds
#   access-denied  this account is not allowed on the pipe
#   error          anything else; Message says what
# Message is empty when connected and says what went wrong otherwise.
function Open-UplinkSession {
    param(
        [string]$PipeName = 'UplinkAutoSwitch',
        [int]$TimeoutSeconds = 5
    )
    $session = New-Object psobject -Property @{
        Status   = 'error'
        Message  = ''
        PipeName = $PipeName
        Pipe     = $null
        Reader   = $null
        Pending  = $null
        NextId   = 1
    }
    $missing = 'no pipe named ' + $PipeName + ': the service is not running'
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    $limitMs = [int64][Math]::Max(0, $TimeoutSeconds) * 1000
    while ($true) {
        # Asked before every attempt: Connect waits out its whole time for a pipe that does not exist.
        if ((Test-UplinkPipe -PipeName $PipeName) -eq $false) {
            $session.Status = 'not-running'
            $session.Message = $missing
            return $session
        }
        $sliceMs = [int][Math]::Max(1, [Math]::Min(500, $limitMs - $watch.ElapsedMilliseconds))
        $pipe = $null
        try {
            # Identification: the service learns who is calling but cannot act in the caller's name.
            # Asynchronous: otherwise a write would wait behind the read that is kept pending.
            $pipe = New-Object -TypeName System.IO.Pipes.NamedPipeClientStream -ArgumentList @(
                '.', $PipeName,
                [System.IO.Pipes.PipeDirection]::InOut,
                [System.IO.Pipes.PipeOptions]::Asynchronous,
                [System.Security.Principal.TokenImpersonationLevel]::Identification)
            $pipe.Connect($sliceMs)
            # UTF-8 without byte order mark, here and for what is written.
            $encoding = New-Object -TypeName System.Text.UTF8Encoding -ArgumentList @($false)
            $session.Reader = New-Object -TypeName System.IO.StreamReader -ArgumentList @($pipe, $encoding, $false, 4096, $true)
            $session.Pipe = $pipe
            $session.Status = 'ok'
            return $session
        }
        catch {
            $failure = Get-UplinkBaseException -ErrorRecord $_
            if ($null -ne $pipe) {
                try { $pipe.Dispose() } catch { }
            }
            $session.Reader = $null
            $session.Pipe = $null
            if ($failure -is [System.UnauthorizedAccessException]) {
                $session.Status = 'access-denied'
                $session.Message = 'this account is not allowed on the pipe of the service'
                return $session
            }
            # No free connection within the slice: a TimeoutException, or on Windows PowerShell 5.1
            # an IOException carrying error 121 (the semaphore timeout period has expired).
            $busy = $failure -is [System.TimeoutException]
            if ($failure -is [System.IO.IOException] -and (($failure.HResult -band 0xFFFF) -eq 121)) {
                $busy = $true
            }
            if (-not $busy) {
                $session.Status = 'error'
                $session.Message = $failure.GetType().FullName + ': ' + $failure.Message
                return $session
            }
        }
        if ($watch.ElapsedMilliseconds -ge $limitMs) {
            if ((Test-UplinkPipe -PipeName $PipeName) -eq $false) {
                $session.Status = 'not-running'
                $session.Message = $missing
            }
            else {
                $session.Status = 'timeout'
                $session.Message = 'no connection to the service within ' + $TimeoutSeconds + ' s'
            }
            return $session
        }
    }
}

# Waits up to TimeoutMs for one line from the service. Returns an object whose Status is 'ok'
# (Line holds the text), 'timeout' or 'disconnected'. After a timeout the read stays pending in
# the session and the next call resumes it: starting a second read on the same reader is an error.
function Read-UplinkLine {
    param(
        [Parameter(Mandatory = $true)]$Session,
        [int]$TimeoutMs = 0
    )
    $read = New-Object psobject -Property @{ Status = 'timeout'; Line = $null; Message = '' }
    if ($null -eq $Session.Reader) {
        $read.Status = 'disconnected'
        $read.Message = 'the session is not open'
        return $read
    }
    $line = $null
    try {
        if ($null -eq $Session.Pending) {
            $Session.Pending = $Session.Reader.ReadLineAsync()
        }
        if (-not $Session.Pending.Wait([Math]::Max(0, $TimeoutMs))) {
            return $read
        }
        $line = $Session.Pending.Result
    }
    catch {
        $failure = Get-UplinkBaseException -ErrorRecord $_
        $Session.Pending = $null
        $read.Status = 'disconnected'
        $read.Message = $failure.GetType().FullName + ': ' + $failure.Message
        return $read
    }
    $Session.Pending = $null
    if ($null -eq $line) {
        $read.Status = 'disconnected'
        $read.Message = 'the service closed the connection'
        return $read
    }
    $read.Status = 'ok'
    $read.Line = $line
    return $read
}

# $true while the connection is open. It does not wait and sends nothing: it looks at the read
# that is kept pending, which ends as soon as the service closes its side or stops.
function Test-UplinkSession {
    param($Session)
    if ($null -eq $Session -or $Session.Status -ne 'ok' -or $null -eq $Session.Reader) {
        return $false
    }
    try {
        if ($null -eq $Session.Pending) {
            $Session.Pending = $Session.Reader.ReadLineAsync()
        }
        if (-not $Session.Pending.IsCompleted) {
            return $true
        }
        if ($Session.Pending.IsFaulted -or $Session.Pending.IsCanceled) {
            return $false
        }
        # A line that arrived meanwhile stays there for the next request to look at.
        return ($null -ne $Session.Pending.Result)
    }
    catch {
        return $false
    }
}

# Sends one request and waits for its answer. Commands: status, shutdown-prepare,
# shutdown-confirm, shutdown-cancel (with -Confirmed to drop a confirmed shutdown too), ics-on,
# ics-off, ics-auto, pause, resume. Always returns an object:
#   Status    ok            an answer arrived; Ok, Code and Message are those of the service
#             timeout       no answer within TimeoutSeconds; the request may still complete in the
#                           service, the session stays usable and the late answer is discarded
#             disconnected  the connection is gone (the service stopped or closed it)
#             error         the answer could not be understood
#   Ok        $true only when the service answered that the request succeeded
#   Code      the code of the service ('ok', 'ics-failed', ...) or, without an answer, the Status
#   Message   the message of the service, or what went wrong
#   Response  the whole answer as an object (ics, changed, status, ...); $null without an answer
#   Raw       the answer line as received; '' without an answer
#   Id        the number this request was sent with
# Requests are numbered; a line that carries the number of another request is the late answer to
# a request that timed out here, and is discarded.
# Progress, when given, is called with the whole seconds waited so far, every ProgressSeconds,
# while the answer is awaited. What it throws ends the wait; the session stays usable.
function Invoke-UplinkRequest {
    param(
        [Parameter(Mandatory = $true)]$Session,
        [Parameter(Mandatory = $true)][string]$Command,
        [switch]$Confirmed,
        [int]$TimeoutSeconds = 60,
        [scriptblock]$Progress = $null,
        [int]$ProgressSeconds = 5
    )
    $result = New-Object psobject -Property @{
        Status   = 'error'
        Ok       = $false
        Code     = 'error'
        Message  = ''
        Response = $null
        Raw      = ''
        Id       = 0
    }
    if ($Session.Status -ne 'ok' -or $null -eq $Session.Pipe -or $null -eq $Session.Reader) {
        $result.Status = 'disconnected'
        $result.Code = 'disconnected'
        $result.Message = 'the session is not open'
        return $result
    }

    $id = [int]$Session.NextId
    $Session.NextId = $id + 1
    $result.Id = $id
    $body = [ordered]@{ v = 1; id = $id; cmd = $Command }
    if ($Confirmed) {
        $body['confirmed'] = $true
    }
    # -Compress: the whole request on one line.
    $json = ConvertTo-Json -InputObject $body -Compress
    $encoding = New-Object -TypeName System.Text.UTF8Encoding -ArgumentList @($false)
    $bytes = $encoding.GetBytes($json + "`n")

    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    $limitMs = [int64][Math]::Max(0, $TimeoutSeconds) * 1000
    $waitForAnswer = $true
    try {
        # With a time limit of its own: a service that does not read must not block the script.
        $write = $Session.Pipe.WriteAsync($bytes, 0, $bytes.Length)
        while (-not $write.Wait(100)) {
            if ($watch.ElapsedMilliseconds -ge $limitMs) {
                # Part of the line may be on its way: this connection cannot be used again.
                Close-UplinkSession -Session $Session
                $result.Status = 'timeout'
                $result.Code = 'timeout'
                $result.Message = 'the request could not be delivered within ' + $TimeoutSeconds + ' s'
                return $result
            }
        }
    }
    catch {
        # The service closed the connection. When it refuses one it first writes a line, without
        # a number, that says why: that line can still be read.
        $failure = Get-UplinkBaseException -ErrorRecord $_
        $result.Status = 'disconnected'
        $result.Code = 'disconnected'
        $result.Message = 'the request could not be sent: ' + $failure.Message
        $waitForAnswer = $false
        $watch = [System.Diagnostics.Stopwatch]::StartNew()
        $limitMs = 1000
    }

    $stepMs = [int64][Math]::Max(1, $ProgressSeconds) * 1000
    $nextProgressMs = $stepMs
    while ($true) {
        $leftMs = $limitMs - $watch.ElapsedMilliseconds
        $read = Read-UplinkLine -Session $Session -TimeoutMs ([int][Math]::Max(1, [Math]::Min(250, $leftMs)))
        if ($read.Status -eq 'timeout') {
            if (($limitMs - $watch.ElapsedMilliseconds) -le 0) {
                if ($waitForAnswer) {
                    $result.Status = 'timeout'
                    $result.Code = 'timeout'
                    $result.Message = 'no answer from the service within ' + $TimeoutSeconds + ' s'
                }
                else {
                    Close-UplinkSession -Session $Session
                }
                return $result
            }
            if ($waitForAnswer -and $null -ne $Progress -and $watch.ElapsedMilliseconds -ge $nextProgressMs) {
                $nextProgressMs = $nextProgressMs + $stepMs
                & $Progress ([int][Math]::Floor($watch.Elapsed.TotalSeconds))
            }
            continue
        }
        if ($read.Status -ne 'ok') {
            if ($waitForAnswer) {
                $result.Status = 'disconnected'
                $result.Code = 'disconnected'
                $result.Message = $read.Message
            }
            Close-UplinkSession -Session $Session
            return $result
        }
        $line = [string]$read.Line
        if ($line.Trim().Length -eq 0) {
            continue
        }
        $answer = $null
        try {
            $answer = ConvertFrom-Json -InputObject $line
        }
        catch {
            $answer = $null
        }
        if ($null -eq $answer -or -not ($answer -is [System.Management.Automation.PSCustomObject])) {
            if (-not $waitForAnswer) {
                continue
            }
            $result.Status = 'error'
            $result.Code = 'error'
            $result.Message = 'the answer of the service is not a JSON object'
            $result.Raw = $line
            return $result
        }
        # Under strict mode a missing property cannot simply be read.
        $answerId = $null
        $idProperty = $answer.PSObject.Properties['id']
        if ($null -ne $idProperty) {
            $answerId = $idProperty.Value
        }
        if ($null -ne $answerId -and $answerId -ne $id) {
            # The late answer to an earlier request that timed out here.
            continue
        }
        if (-not $waitForAnswer -and $null -ne $answerId) {
            # The request never left: nothing can carry its number.
            continue
        }
        $result.Status = 'ok'
        $result.Response = $answer
        $result.Raw = $line
        $result.Ok = $false
        $result.Code = ''
        $result.Message = ''
        $okProperty = $answer.PSObject.Properties['ok']
        if ($null -ne $okProperty -and $okProperty.Value -is [bool] -and $okProperty.Value) {
            $result.Ok = $true
        }
        $codeProperty = $answer.PSObject.Properties['code']
        if ($null -ne $codeProperty -and $null -ne $codeProperty.Value) {
            $result.Code = [string]$codeProperty.Value
        }
        $messageProperty = $answer.PSObject.Properties['message']
        if ($null -ne $messageProperty -and $null -ne $messageProperty.Value) {
            $result.Message = [string]$messageProperty.Value
        }
        if (-not $waitForAnswer) {
            # The last word of a service that closed the connection.
            Close-UplinkSession -Session $Session
        }
        return $result
    }
}

# Closes the connection: for the service the session ends here. Safe to call twice, and on a
# session that never opened.
function Close-UplinkSession {
    param($Session)
    if ($null -eq $Session) {
        return
    }
    # The pipe only: the reader owns nothing else, and the read it keeps pending ends with the pipe.
    if ($null -ne $Session.Pipe) {
        try { $Session.Pipe.Dispose() } catch { }
    }
    $Session.Reader = $null
    $Session.Pipe = $null
    $Session.Pending = $null
    if ($Session.Status -eq 'ok') {
        $Session.Status = 'closed'
    }
}
