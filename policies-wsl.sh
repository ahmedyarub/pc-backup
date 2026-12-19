#!/bin/bash
# Exclusions for the WSL sources (from backup-plan.json), applied by root's Kopia, connected to the same repository
# as Windows. KOPIA_CONFIG_PATH picks the repository (Drive by default, the SSD's ssd.config for the SSD).
set -e
exec python3 - "${PLAN:-$(dirname "$0")/backup-plan.json}" <<'EOF'
import json, subprocess, sys
K = '/home/ahmed/.local/bin/kopia'
plan = json.load(open(sys.argv[1], encoding='utf-8-sig'))
pats = lambda s: [r['pattern'] for r in s['rules'] if r.get('enabled', True)]
common = [p for s in plan['sets'] if s['id'] == 'wsl-all' for p in pats(s)]
for s in plan['sets']:
    if s.get('platform') == 'wsl' and s.get('source'):
        subprocess.run([K, 'policy', 'set', s['source'], '--clear-ignore'], check=True)
        args = ['--add-ignore=' + p for p in common + pats(s)]
        if args:
            subprocess.run([K, 'policy', 'set', s['source'], *args], check=True)
print('WSL policies applied.')
EOF
