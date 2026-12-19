#!/usr/bin/env bash
# Оновлення модуля KMM.Harvester на сервері Lampac NG повним набором змін
# (обнулення БД, зависання Chrome/CfBrowser, екстрактори по файлах сайтів, адреси/дзеркала, UaKinoTV, ASHDI).
#
# Запуск (від root):
#   curl -fsSL https://raw.githubusercontent.com/mastermagic98/lampac_ng_harvester/claude/project-thread-qdljpe/deploy/update-harvester.sh | bash
# або, якщо скрипт уже на сервері:  bash update-harvester.sh
#
# Параметри (необов'язкові, через змінні середовища):
#   MOD=/шлях/до/mods/KMM.Harvester   — папка модуля (інакше шукається автоматично)
#   CT=назва_контейнера               — docker-контейнер Lampac (інакше шукається за монтуванням папки)
#   BRANCH=main                       — гілка репозиторію (за замовчуванням зведена гілка з усіма змінами)
#   DRY=1                             — лише показати, що буде зроблено
#   SRC_TGZ=/шлях/архів.tar.gz         — поставити з уже завантаженого архіву гілки (без інтернету)
#
# config.json і база знайденого лежать у <корінь Lampac>/database/Harvester — скрипт їх НЕ чіпає,
# лише робить їх резервну копію. test_titles.json у папці модуля зберігається.
set -euo pipefail

REPO=mastermagic98/lampac_ng_harvester
BRANCH=${BRANCH:-claude/project-thread-qdljpe}
say(){ printf '\n>>> %s\n' "$*"; }
die(){ printf '\n!!! %s\n' "$*" >&2; exit 1; }

# 1. Папка модуля
if [ -z "${MOD:-}" ]; then
  mapfile -t found < <(find / -xdev \( -path /proc -o -path /sys -o -path '/var/lib/docker/overlay2' -o -name '*backup*' \) -prune -o \
      -path '*/mods/KMM.Harvester/manifest.json' -print 2>/dev/null | xargs -r -n1 dirname)
  [ ${#found[@]} -eq 0 ] && die "Не знайшов mods/KMM.Harvester. Вкажіть шлях: MOD=/шлях/до/mods/KMM.Harvester bash $0"
  [ ${#found[@]} -gt 1 ] && { printf '  %s\n' "${found[@]}"; die "Знайдено кілька папок модуля. Вкажіть потрібну: MOD=... bash $0"; }
  MOD=${found[0]}
fi
[ -f "$MOD/manifest.json" ] || die "У $MOD немає manifest.json — це не папка модуля."
ROOT=$(dirname "$(dirname "$MOD")")   # <корінь>/mods/KMM.Harvester -> <корінь>
say "Модуль: $MOD"

# 2. Контейнер
if [ -z "${CT:-}" ] && command -v docker >/dev/null; then
  for c in $(docker ps --format "{{.Names}}" 2>/dev/null); do
    if docker inspect -f '{{range .Mounts}}{{.Source}}{{"\n"}}{{end}}' "$c" | grep -qxE "$(printf '%s|%s|%s' "$MOD" "$(dirname "$MOD")" "$ROOT")"; then CT=$c; break; fi
  done
fi
say "Контейнер: ${CT:-не знайдено (перезапустіть Lampac вручну)}"

# 3. Завантаження і перевірка
TMP=$(mktemp -d); trap 'rm -rf "$TMP"' EXIT
say "Завантажую $REPO@$BRANCH"
if [ -n "${SRC_TGZ:-}" ]; then cp "$SRC_TGZ" "$TMP/src.tgz"; else curl -fsSL --retry 3 "https://codeload.github.com/$REPO/tar.gz/refs/heads/$BRANCH" -o "$TMP/src.tgz" || die "Не вдалося завантажити архів гілки $BRANCH"; fi
mkdir "$TMP/src" && tar -xzf "$TMP/src.tgz" -C "$TMP/src" --strip-components=1
for p in manifest.json ModInit.cs OnlineApi.cs Controllers Core Extractors SearchEngine Core/HarvesterDB.cs Extractors/Common/SiteBase.cs; do
  [ -e "$TMP/src/$p" ] || die "В архіві немає $p — оновлення скасовано, сервер не змінено."
done
say "Архів у порядку ($(find "$TMP/src/Extractors" -name '*.cs' | wc -l) файлів екстракторів)"
[ "${DRY:-0}" = 1 ] && { say "DRY=1: нічого не змінено"; exit 0; }

# 4. Резервні копії
STAMP=$(date +%F_%H%M%S); BK=$ROOT/harvester_backup_$STAMP
mkdir -p "$BK"
cp -a "$MOD" "$BK/KMM.Harvester"
# Модуль пише базу на ходу: tar тоді повертає 1 ("file changed as we read it"), архів при цьому створено.
if [ -d "$ROOT/database/Harvester" ]; then
  rc=0; tar -czf "$BK/database_Harvester.tgz" --warning=no-file-changed -C "$ROOT/database" Harvester || rc=$?
  [ "$rc" -le 1 ] || die "Не вдалося зробити копію бази (tar код $rc)."
fi
say "Резервна копія: $BK"

# 5. Синхронізація коду модуля (старі файли видаляються, щоб не лишилось дублікатів класів)
rm -rf "$MOD/Controllers" "$MOD/Core" "$MOD/Extractors" "$MOD/SearchEngine" "$MOD/bin" "$MOD/obj"
rm -f "$MOD"/*.cs
cp -a "$TMP/src/Controllers" "$TMP/src/Core" "$TMP/src/Extractors" "$TMP/src/SearchEngine" \
      "$TMP/src/ModInit.cs" "$TMP/src/OnlineApi.cs" "$TMP/src/manifest.json" "$MOD/"
[ -f "$MOD/test_titles.json" ] || cp "$TMP/src/test_titles.json" "$MOD/" 2>/dev/null || true
say "Код модуля оновлено"

# 6. Перезапуск
if [ -n "${CT:-}" ]; then
  docker restart "$CT" >/dev/null && say "Контейнер $CT перезапущено. Перевірка: docker logs --tail 100 -f $CT"
else
  say "Перезапустіть Lampac вручну (systemctl restart lampac або ваш спосіб)."
fi
echo "Відкат: rm -rf '$MOD' && cp -a '$BK/KMM.Harvester' '$MOD' і перезапуск."
