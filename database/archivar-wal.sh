#!/bin/sh
# archive_command de PostgreSQL (docker-compose.prod.yml): $1 = ruta del segmento, $2 = su nombre.
# Deja cada segmento comprimido en el tránsito, de donde lo recoge `tecnm backup continuo`.
#
# Siempre sale con 0: si saliera con error, PostgreSQL guardaría WAL sin límite y un respaldo atascado llenaría el disco
# y detendría la base. Ante cualquier problema se sacrifica la cadena (CORTADA); el CLI lo detecta y empieza otra.
T=/var/lib/postgresql/continuo
MINIMO_LIBRE_KB=1048576

[ -d "$T" ] || exit 0           # respaldo continuo apagado
[ -e "$T/CORTADA" ] && exit 0
case "$2" in *[!0-9A-F]*) exit 0 ;; esac   # solo segmentos: ni .backup ni .history

cortar() { rm -f "$T/.$2.tmp"; echo "$1" > "$T/CORTADA"; exit 0; }

# PostgreSQL repite un segmento si se apagó antes de anotar que ya estaba.
if [ -e "$T/$2.zst" ]; then
  zstd -dqc "$T/$2.zst" | cmp -s - "$1" && exit 0
  rm -f "$T/$2.zst"
fi

tope=$(cat "$T/tope-kb" 2>/dev/null || echo 5242880)
[ "$(du -sk "$T" | cut -f1)" -gt "$tope" ] && cortar "el transito llego a su tope" "$2"
[ "$(df -Pk "$T" | awk 'NR==2 {print $4}')" -lt "$MINIMO_LIBRE_KB" ] && cortar "queda menos de 1 GB libre en el disco de la base" "$2"

zstd -q -3 -f "$1" -o "$T/.$2.tmp" && sync "$T/.$2.tmp" && mv "$T/.$2.tmp" "$T/$2.zst" || cortar "no se pudo guardar el segmento $2" "$2"
exit 0
