#!/usr/bin/env bash
# Замер стабильности пиксельного рендера в открытой в редакторе сцене (PixelStabilityProbe).
#   Tools~/probe.sh [--recompile] "<label> path=dolly frames=60 speed=4 [noshadows] [faces] [noedges] [crops] [err=..]"
# Несколько замеров подряд: по одному аргументу на замер. Отчёты — RetroRiding/PixelRenderProbe/<label>.txt.
set -e
U=/c/Users/EliotByte/AppData/Local/Unity/bin/unity
cd "$(dirname "$0")/../../../.."   # RetroRiding/

if [ "$1" = "--recompile" ]; then
	shift
	$U command script recompile --no-banner --result-only >/dev/null || true
	sleep 3
	for i in $(seq 1 60); do
		s=$($U command script recompile_status --no-banner --result-only 2>&1 || true)
		echo "$s" | grep -q -E '"(completed|up_to_date|idle)"' && break
		sleep 3
	done
	if echo "$s" | grep -q '"failed": true'; then echo "$s"; exit 1; fi
fi

# Ждём, пока редактор ответит (после перекомпиляции идёт перезагрузка домена).
for i in $(seq 1 60); do
	r=$($U command script eval --code '1+1' --no-banner --result-only 2>&1 || true)
	[ "$r" = "2" ] && break
	sleep 3
done
sleep 2

for args in "$@"; do
	$U command script eval --timeout 900 --code "EliotByte.PixelRender.Editor.Diagnostics.PixelStabilityProbe.Run(\"$args\")" \
		--no-banner --result-only --timeout 900 2>&1 | sed -e 's/\\r//g' -e 's/\\n/\n/g' -e 's/^"//' -e 's/"$//'
done
