# E2E 验证：阻塞唤醒（mail/tasks 长轮询）+ 调用链回放
$ErrorActionPreference = 'Stop'
$token = (Get-Content "$env:LOCALAPPDATA\AgentDock\service-token" -Raw).Trim()
$base = 'http://127.0.0.1:18765'

function New-Client {
    $c = [System.Net.Http.HttpClient]::new()
    $c.Timeout = [TimeSpan]::FromSeconds(90)
    $c.DefaultRequestHeaders.Add('X-AgentDock-Token', $token)
    # MCP streamable-http 要求同时接受 JSON 与 SSE
    $c.DefaultRequestHeaders.Add('Accept', 'application/json, text/event-stream')
    return $c
}

function Invoke-Mcp($client, $id, $method, $params) {
    $payload = @{ jsonrpc = '2.0'; id = $id; method = $method; params = $params } | ConvertTo-Json -Depth 10
    $content = [System.Net.Http.StringContent]::new($payload, [System.Text.Encoding]::UTF8, 'application/json')
    $resp = $client.PostAsync("$base/mcp", $content).Result
    $text = $resp.Content.ReadAsStringAsync().Result
    if (-not $resp.IsSuccessStatusCode) { throw "MCP $method -> $($resp.StatusCode): $($text.Substring(0, [Math]::Min(300, $text.Length)))" }
    # SSE 帧里取 data: 行；纯 JSON 则直接解析
    if ($text -match '(?m)^data:\s*(\{.*\})\s*$') {
        return ($Matches[1] | ConvertFrom-Json)
    }
    return ($text | ConvertFrom-Json)
}

function Invoke-Tool($client, $id, $name, $arguments) {
    $r = Invoke-Mcp $client $id 'tools/call' @{ name = $name; arguments = $arguments }
    if ($null -eq $r.result -or $null -eq $r.result.content -or $r.result.content.Count -eq 0) {
        Write-Host "DEBUG tool=$name raw="
        ($r | ConvertTo-Json -Depth 10) | Write-Host
        throw "tool $name 返回没有 content"
    }
    $text = $r.result.content[0].text
    return ($text | ConvertFrom-Json)
}

function Get-Json($client, $path) {
    $resp = $client.GetAsync("$base$path").Result
    $text = $resp.Content.ReadAsStringAsync().Result
    if (-not $resp.IsSuccessStatusCode) { throw "GET $path -> $($resp.StatusCode): $text" }
    return $text | ConvertFrom-Json
}

$client = New-Client
$results = [ordered]@{}

# --- T1: 空邮箱超时（e2e-b 尚无邮件） ---
$sw = [System.Diagnostics.Stopwatch]::StartNew()
$r = Get-Json $client '/api/mail/wait?agent=e2e-b&timeout=2'
$sw.Stop()
$results['T1_empty_mailbox_timeout'] = @{
    count = $r.count
    seconds = [math]::Round($sw.Elapsed.TotalSeconds, 2)
    ok = ($r.count -eq 0 -and $sw.Elapsed.TotalSeconds -ge 1.8 -and $sw.Elapsed.TotalSeconds -lt 8)
}

# --- T2: 投递后立即返回 ---
$sent = Invoke-Tool $client 1 'agentdock_mail_send' @{
    fromAgentId = 'e2e-a'; toAgentId = 'e2e-b'; subject = '已有未读'; body = 'pre-existing unread' }
$sw.Restart()
$r = Get-Json $client '/api/mail/wait?agent=e2e-b&timeout=10'
$sw.Stop()
$results['T2_existing_unread_immediate'] = @{
    mcp_send_commit = $sent.commitSha
    count = $r.count
    seconds = [math]::Round($sw.Elapsed.TotalSeconds, 2)
    ok = ($r.count -ge 1 -and $sw.Elapsed.TotalSeconds -lt 4)
}

# --- T3: 关键——挂起中投递应立即唤醒 ---
$waitClient = New-Client
$waitTask = $waitClient.GetAsync("$base/api/mail/wait?agent=e2e-a&timeout=25")
Start-Sleep -Milliseconds 900
$sw.Restart()
$null = Invoke-Tool $client 2 'agentdock_mail_send' @{
    fromAgentId = 'e2e-b'; toAgentId = 'e2e-a'; subject = '阻塞唤醒'; body = 'blocking wakeup' }
$wakeJson = $waitTask.Result.Content.ReadAsStringAsync().Result | ConvertFrom-Json
$sw.Stop()
$results['T3_blocking_wakeup'] = @{
    wait_count = $wakeJson.count
    wake_latency_seconds = [math]::Round($sw.Elapsed.TotalSeconds, 2)
    subjects = @($wakeJson.messages | ForEach-Object { $_.subject })
    ok = ($wakeJson.count -ge 1 -and $sw.Elapsed.TotalSeconds -lt 3)
}

# --- T4: tasks/wait 阻塞中派任务应唤醒 ---
$taskClient = New-Client
$taskWait = $taskClient.GetAsync("$base/api/tasks/wait?agent=e2e-a&timeout=25")
Start-Sleep -Milliseconds 900
$sw.Restart()
$created = Invoke-Tool $client 3 'agentdock_create_task' @{
    leaderAgentId = 'e2e-a'; prompt = '阻塞唤醒任务验证'; repositoryPath = 'C:\Users\Vale_de_Mont\Workspace\OpenSourceDev\AgentDock'; allowNoChanges = $true }
$taskWaitJson = $taskWait.Result.Content.ReadAsStringAsync().Result | ConvertFrom-Json
$sw.Stop()
$results['T4_task_wait_wakeup'] = @{
    created_task = $created.id
    task_count = $taskWaitJson.count
    wake_latency_seconds = [math]::Round($sw.Elapsed.TotalSeconds, 2)
    ok = ($taskWaitJson.count -ge 1 -and $sw.Elapsed.TotalSeconds -lt 5)
}

# --- T5: MCP 工具面包含三个新工具 ---
$listJson = Invoke-Mcp $client 4 'tools/list' @{}
$names = @($listJson.result.tools | ForEach-Object { $_.name })
$expected = @('agentdock_mail_wait', 'agentdock_tasks_wait', 'agentdock_call_log')
$missing = @($expected | Where-Object { $names -notcontains $_ })
$results['T5_tools_present'] = @{
    total_tools = $names.Count
    missing = $missing
    ok = ($missing.Count -eq 0)
}

# --- T6: 调用链回放 ---
$logPayload = Invoke-Tool $client 5 'agentdock_call_log' @{ limit = 50 }
$results['T6_call_log'] = @{
    count = $logPayload.count
    kinds = @($logPayload.entries | ForEach-Object { $_.kind } | Select-Object -Unique)
    sample = @($logPayload.entries | Select-Object -First 4 | ForEach-Object { "$($_.kind) $($_.fromAgent)->$($_.toAgent) dur=$($_.durationMs)" })
    ok = ($logPayload.count -ge 3)
}

$client.Dispose(); $waitClient.Dispose(); $taskClient.Dispose()

$allOk = $true
foreach ($k in $results.Keys) { if (-not $results[$k].ok) { $allOk = $false } }
$results | ConvertTo-Json -Depth 6
"ALL_OK=$allOk"
