#!/usr/bin/env bash
# Prompt 5 (G1). Usage: zap-gate.sh <zap-report.json> <title>
# Writes every High and Medium alert to the job summary; exits 1 only when there is a High.
set -euo pipefail
report="$1"; title="$2"
high=$(jq '[.site[]?.alerts[]? | select(.riskcode == "3")] | length' "$report")
medium=$(jq '[.site[]?.alerts[]? | select(.riskcode == "2")] | length' "$report")
{
  echo "### $title"
  echo "High: $high, Medium: $medium"
  jq -r '.site[]?.alerts[]? | select(.riskcode == "3" or .riskcode == "2")
         | "- **\(if .riskcode == "3" then "High" else "Medium" end)** \(.name) (plugin \(.pluginid), \(.count // (.instances | length)) instances)"' "$report"
  echo
} >> "${GITHUB_STEP_SUMMARY:-/dev/stdout}"
if [ "$high" -gt 0 ]; then echo "ZAP found $high High alert(s) in $title"; exit 1; fi
