param([Parameter(Mandatory)][string]$Executable)
$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom([IO.Path]::ChangeExtension((Resolve-Path $Executable).Path, '.dll'))
$flags = [Reflection.BindingFlags]'Public,NonPublic,Static'
$adapters = $assembly.GetType('FF.AgentCollaboration.Engines.SubscriptionQuota', $true)
$copilot = $assembly.GetType('FF.AgentCollaboration.Engines.CopilotEngine', $true)

function Parse-Quota($method, $json, $plan) {
    $node = [Text.Json.Nodes.JsonNode]::Parse($json)
    $owner = if ($method -eq 'ParseAccountQuota') { $copilot } else { $adapters }
    $arguments = if ($plan) { ,([object[]]@($plan,$node)) } else { ,([object[]]@(,$node)) }
    return $owner.GetMethod($method,$flags).Invoke($null,$arguments)
}

$go = Parse-Quota ParseGo '{"usage":{"rolling":{"percent":10,"resetsAt":"2030-01-01T00:00:00Z"},"weekly":{"percent":100},"monthly":{"percent":5}}}'
if (($go.Buckets.RemainingPercent -join ',') -ne '90,0,95' -or $go.Buckets[0].ResetsAt -ne 1893456000) { throw 'OpenCode cycles or ISO reset' }
$glm = Parse-Quota ParseGlm '{"data":{"limits":[{"type":"TOKENS_LIMIT","unit":3,"number":5,"percentage":100},{"type":"TOKENS_LIMIT","unit":6,"number":1,"percentage":50},{"type":"TIME_LIMIT","unit":5,"number":1,"percentage":0},{"type":"UNKNOWN","percentage":0}]}}'
if (($glm.Buckets.RemainingPercent -join ',') -ne '0,50,100') { throw 'GLM windows or unknown type' }
$coding = Parse-Quota BailianWindows '{"per5Hour":{"percentage":1,"usedQuota":10,"totalQuota":10},"perWeek":{"percentage":0.25,"resetTime":1893456000000},"perBillMonth":{}}' coding-plan
if ($coding.Count -ne 2 -or $coding[0].RemainingAmount -ne 0 -or $coding[1].RemainingPercent -ne 75 -or $coding[1].ResetsAt -ne 1893456000) { throw 'Bailian Coding Plan windows' }
$token = Parse-Quota BailianWindows '{"per5HourPercentage":1,"per1MonthPercentage":0,"per1WeekResetTime":1893456000000,"per2DayPercentage":0.5}' token-plan
if ($token.Count -ne 3 -or $token[0].RemainingPercent -ne 0 -or $token[2].RemainingPercent -ne 50) { throw 'Bailian Token Plan windows' }
$gh = Parse-Quota ParseAccountQuota '{"premium_interactions":{"entitlementRequests":100,"usedRequests":100,"remainingPercentage":0},"chat":{"entitlementRequests":-1},"completions":{"remainingPercentage":55}}'
if ($gh.Buckets.Count -ne 2 -or $gh.Buckets[0].RemainingAmount -ne 0 -or $gh.Buckets[1].RemainingPercent -ne 55 -or !$gh.Message) { throw 'Copilot account snapshots' }
Write-Output 'PASS OpenCode Go, GLM, Bailian Coding/Token Plan and Copilot account windows, zeroes, missing fields and resets'
