# deeprelay usage tracker - prints plan runway from the live API.
$ErrorActionPreference = 'Stop'
$cred = "$env:USERPROFILE\.dsh\.credentials.yaml"
$key = if ($env:DEEPRELAY_API_KEY) { $env:DEEPRELAY_API_KEY }
       else { [regex]::Match((Get-Content $cred -Raw), 'DEEPRELAY_API_KEY:\s*(\S+)').Groups[1].Value }
$h = @{ Authorization = "Bearer $key" }
$s = Invoke-RestMethod -Uri 'https://api.deeprelay.ai/v1/billing/subscription' -Headers $h -TimeoutSec 30
$u = $s.usage; $q = $s.quota

$start = [DateTime]::Parse($u.period_start).ToUniversalTime()
$end   = [DateTime]::Parse($u.period_end).ToUniversalTime()
$now   = [DateTime]::UtcNow
$elapsedH = [Math]::Max(($now - $start).TotalHours, 0.01)
$totalH   = ($end - $start).TotalHours

function Pct($a,$b) { if ($b -eq 0) { 0 } else { 100*$a/$b } }
function Bar($p) { $n = [Math]::Min(20,[int]($p/5)); ('#'*$n).PadRight(20,'.') }

$rows = @(
  @{ n='Monthly input '; used=$u.weighted_input_tokens;        cap=$q.input_tokens_monthly }
  @{ n='Monthly output'; used=$u.weighted_output_tokens;       cap=$q.output_tokens_monthly }
  @{ n='Weekly input  '; used=$u.weekly_weighted_input_tokens; cap=$q.weekly_input_tokens }
  @{ n='Weekly output '; used=$u.weekly_weighted_output_tokens;cap=$q.weekly_output_tokens }
)

"deeprelay - plan '$($s.plan.name)'  |  period $($start.ToString('yyyy-MM-dd')) -> $($end.ToString('yyyy-MM-dd'))"
"elapsed {0:N1}h of {1:N0}h ({2:N1}% of billing period)" -f $elapsedH, $totalH, (Pct $elapsedH $totalH)
""
"{0} {1,13} {2,13}  {3,6}  {4,20} {5}" -f 'window','used','quota','pct','','runway @ this rate'
"-" * 88
foreach ($r in $rows) {
  $p = Pct $r.used $r.cap
  $rate = $r.used / $elapsedH
  $runH = if ($rate -gt 0) { $r.cap / $rate } else { [double]::PositiveInfinity }
  $runD = $runH / 24
  $runway = if ([double]::IsInfinity($runH)) { 'idle' }
            elseif ($runD -gt 3650) { '>10 years' }
            else { "{0:N1} days" -f $runD }
  "{0} {1,13:N0} {2,13:N0}  {3,5:N2}%  {4}  {5}" -f $r.n, $r.used, $r.cap, $p, (Bar $p), $runway
}
""
"list-price value: `${0:N2} of `${1:N0} capped   |   week resets {2}" -f ($u.cost_micro_cents/1000000), ($q.max_usage_micro_cents/1000000), ([DateTime]::Parse($u.week_resets_at).ToUniversalTime().ToString('yyyy-MM-dd HH:mm')) + 'Z'
"raw in {0:N0} (cached {1:N1}%)  out {2:N0}  |  searches {3}/{4}" -f $u.by_model[0].input_tokens, (100*$u.by_model[0].cached_input_tokens/$u.by_model[0].input_tokens), $u.by_model[0].output_tokens, $u.searches, $q.searches_monthly
