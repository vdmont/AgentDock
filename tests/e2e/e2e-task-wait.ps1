# P0 端到端验证：tasks/wait 阻塞唤醒（需要服务以 artifacts/e2e 数据目录启动，
# 且 WorktreesPath 指向可写目录；仓库用 artifacts/e2e/repo）
$ErrorActionPreference = 'Stop'
$token = (Get-Content "$env:LOCALAPPDATA\AgentDock\service-token" -Raw).Trim()
$base = 'http://127.0.0.1:18765'
$repo = 'C:\Users\Vale_de_Mont\Workspace\OpenSourceDev\AgentDock\artifacts\e2e\repo'

function New-Client {
    $c = [System.Net.Http.HttpClient]::new()
    $c.Timeout = [TimeSpan]::FromSeconds(90)
    $c.DefaultRequestHeaders.Add('X-AgentDock-Token', $token)
    $c.DefaultRequestHeaders.Add('Accept', 'application/json, text/event-stream')
    return $c
}
function Invoke-Mcp($client, $id, $method, $params) {
    $payload = @{ jsonrpc='2.0'; id=$id; method=$method; params=$params } | ConvertTo-Json -Depth 10
    $resp = $client.PostAsync("$base/mcp", [System.Net.Http.StringContent]::new($payload,[System.Text.Encoding]::UTF8,'application/json')).Result
    $text = $resp.Content.ReadAsStringAsync().Result
    if (-not $resp.IsSuccessStatusCode) { throw "MCP $method -> $($resp.StatusCode): $text" }
    if ($text -match '(?m)^data:\s*(\{.*\})\s*$') { return ($Matches[1] | ConvertFrom-Json) }
    return ($text | ConvertFrom-Json)
}
function Invoke-Tool($client, $id, $name, $arguments) {
    $r = Invoke-Mcp $client $id 'tools/call' @{ name=$name; arguments=$arguments }
    if ($null -eq $r.result.content -or $r.result.content.Count -eq 0) {
        throw "tool $name 无 content: $($r | ConvertTo-Json -Depth 8)"
    }
    return ($r.result.content[0].text | ConvertFrom-Json)
}

$client = New-Client
$results = [ordered]@{}

# 保证 e2e-a 具备主 Agent 能力且有离线启动规格（用 cmd 快速退出的 worker，避免真跑 agent）
$reg = @{ agent = @{ id='e2e-a'; displayName='E2E e2e-a'; kind='test'; avatarGlyph='E2';
        accentHex='#38BDF8';
        capabilities = @{ canLead=$true; canCode=$false; canReview=$false; canUseTools=$false; supportsStreaming=$false; supportsApproval=$false } };
        callbackUrl='http://127.0.0.1:1/agentdock/tasks'; heartbeatSeconds=300; executionTimeoutSeconds=60;
        launch=@{ command='cmd'; args=@('/c','exit','1'); mode='stdin-json' } } | ConvertTo-Json -Depth 8
$resp = $client.PostAsync("$base/api/agents", [System.Net.Http.StringContent]::new($reg,[System.Text.Encoding]::UTF8,'application/json')).Result
$results['register_e2e_a'] = $resp.IsSuccessStatusCode

# --- T4: tasks/wait 挂起中派任务，应立即唤醒 ---
$waitClient = New-Client
$waitTask = $waitClient.GetAsync("$base/api/tasks/wait?agent=e2e-a&timeout=25")
Start-Sleep -Milliseconds 900
$sw = [System.Diagnostics.Stopwatch]::StartNew()
try {
    $created = Invoke-Tool $client 10 'agentdock_create_task' @{
        leaderAgentId='e2e-a'; prompt='P0 阻塞唤醒验证：tasks/wait'; repositoryPath=$repo; allowNoChanges=$true }
    $results['create_task'] = $created.id
} catch {
    $results['create_task_error'] = $_.Exception.Message
    $created = $null
}
$waitJson = $waitTask.Result.Content.ReadAsStringAsync().Result | ConvertFrom-Json
$sw.Stop()

$results['T4_task_wait_wakeup'] = [ordered]@{
    task_count = $waitJson.count
    wake_latency_sec = [math]::Round($sw.Elapsed.TotalSeconds, 2)
    ok = ($waitJson.count -ge 1 -and $sw.Elapsed.TotalSeconds -lt 6)
}

# --- T4b: 空等待应超时返回 0 ---
$sw.Restart()
$emptyWait = (New-Client).GetAsync("$base/api/tasks/wait?agent=e2e-zzz&timeout=2").Result
$emptyJson = $emptyWait.Content.ReadAsStringAsync().Result | ConvertFrom-Json
$sw.Stop()
$results['T4b_empty_timeout'] = [ordered]@{
    count = $emptyJson.count
    seconds = [math]::Round($sw.Elapsed.TotalSeconds, 2)
    ok = ($emptyJson.count -eq 0 -and $sw.Elapsed.TotalSeconds -ge 1.8)
}

# --- T6: call_log 应包含 task.submit ---
$log = Invoke-Tool $client 11 'agentdock_call_log' @{ limit=50 }
$results['T6_call_log'] = [ordered]@{
    count = $log.count
    kinds = @($log.entries | ForEach-Object { $_.kind } | Select-Object -Unique)
    ok = (@($log.entries | Where-Object { $_.kind -eq 'task.submit' }).Count -ge 1)
}

$client.Dispose(); $waitClient.Dispose()
$allOk = $true
foreach ($k in $results.Keys) { if ($results[$k] -is [hashtable] -and -not $results[$k].ok) { $allOk = $false } }
$results | ConvertTo-Json -Depth 6
"ALL_OK=$allOk"
