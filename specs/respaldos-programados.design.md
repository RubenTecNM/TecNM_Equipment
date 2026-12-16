# Diseño — Respaldos programados, verificables y con segundo destino

Estado: **implementado** (2026-12-14; aprobado el mismo día con la revisión técnica de la sección "Garantías"). El detalle
vigente está en `specs/deployment.spec.md` (sección "Respaldos" del CLI `tecnm`). Pendiente: pruebas reales con USB,
carpeta de red y corte de energía (plan, tarea 11).

## Por qué

Hoy el CLI tiene **un** respaldo fijo: una tarea diaria a las 02:00 que saca `pg_dump -Fc` de la base y un `tar.gz`
de **todos** los documentos, conserva los últimos 14 y los deja en `database/backups/`, en el mismo disco que la
base. El administrador no puede elegir horario, ni destino, ni retención; nada comprueba que un respaldo se pueda
restaurar, y si muere el disco del servidor se pierden los datos **y** los respaldos.

El servidor del instituto también atiende otros sistemas: el respaldo debe gastar lo mínimo de CPU, RAM y disco,
ceder ante los demás procesos y no repetir trabajo.

## Objetivos

1. **Consistencia:** cada punto de recuperación es una base y unos documentos que cuadran entre sí.
2. **Base completa en cada punto**, de noche por omisión.
3. **Horarios, retención y destinos** los administra el ADMIN desde el panel del CLI (listas de selección, sin
   teclear horas) y por comando directo (`--json`).
4. **Segundo destino con todos los puntos**, no solo los semanales: si el disco principal muere a mitad de semana,
   se recupera el último punto diario. La copia solo transfiere lo que falta.
5. **Integridad verificable** por hashes, **manifiesto** por punto con sus dependencias, **protección** contra
   borrar lo que todavía se necesita y **restauración de prueba** periódica.
6. **Tolerar** un segundo destino desconectado o lleno, y funcionar con **discos externos** y **carpetas de red**.
7. **Ahorro:** no respaldar si nada cambió, posponer si el servidor está ocupado y correr con prioridad mínima.

## No objetivos

- Subir a la nube, cifrar los respaldos o avisar por correo cuando uno falla (se pueden agregar después).
- Recuperación a un instante exacto (PITR con WAL): el grano es el punto de respaldo. Hecho aparte: `specs/respaldos-continuos.design.md`.
- Respaldar la configuración (`.env.prod`, certificados): ya tiene su propio flujo en el CLI.

## Anti-objetivos (lo que haría fracasar el diseño aunque "funcione")

- Un punto que aparece completo en un destino pero al que le falta un archivo.
- Que la limpieza de retención borre algo de lo que depende un punto que se conserva.
- Que el CLI borre archivos de una carpeta que no es suya (el admin eligió `D:\` por error, o el disco USB no está
  montado y la ruta apunta al disco del sistema).
- Que el respaldo frene la API u otros sistemas del servidor en horario de uso.

## Hechos que deciden el diseño

- La base pesa hoy **~300 KB** comprimida; `pg_dump` tarda segundos y es una foto consistente (una transacción).
- Los documentos (`documents`, tope de **5 MB** cada uno, PDF/JPEG/PNG) son **inmutables**: nombre GUID en disco,
  nunca se modifican ni se borran físicamente (regla 20). Son lo único que crece de verdad.
- El archivo de un documento se escribe en disco **antes** del `COMMIT` de su fila (`documents`); si la transacción
  falla, se compensa. Por eso, si se toma primero la base y luego los archivos, todo documento que la base nombra ya
  está en disco.
- PDF y JPEG ya vienen comprimidos: volver a comprimirlos gasta CPU sin ahorrar espacio.
- La tarea de Windows corre en la sesión del usuario (`InteractiveToken`, porque ahí vive Docker Desktop): las
  **unidades de red mapeadas** (`Z:`) no siempre existen en una tarea programada; las rutas UNC (`\\srv\carpeta`) sí.

## Enfoques considerados

### A. Lo aprobado en la conversación: base completa + tar diferencial de documentos desde el completo semanal, y sincronizar todos los puntos al segundo destino

Funciona, pero al analizar almacenamiento y rendimiento tiene tres costos:

| Aspecto | Costo |
|---|---|
| Almacenamiento | Cada completo semanal vuelve a guardar **todos** los documentos. Con 2 GB de documentos y la retención por omisión (4 semanales + 6 mensuales = 10 completos vivos) son ~20 GB, en **cada** destino. Los diferenciales acumulativos también repiten: el del sábado contiene todo lo de lunes a viernes otra vez. |
| Rendimiento | Cada domingo se leen y escriben los 2 GB completos (y se copian por red al segundo destino), aunque solo hayan llegado 20 MB nuevos. Es el mayor golpe de disco y red de la semana sobre un servidor compartido. |
| Confiabilidad | Un `tar` dañado invalida todos sus documentos y todos los puntos que dependen de él. Verificar un `tar` exige leerlo entero. |

### B. Elegido: almacén por contenido (cada documento se guarda una sola vez) + base completa por punto + manifiesto

Los documentos ya no van en `tar`: cada archivo se guarda **una vez**, con su hash SHA-256 como nombre, en un
almacén compartido por todos los puntos. Cada punto es un **manifiesto** que dice qué base y qué documentos lo
forman.

| Aspecto | A (tar diferencial) | B (almacén por contenido) |
|---|---|---|
| Almacenamiento (2 GB de docs, +20 MB/sem.) | ~20 GB por destino | ~2 GB + lo nuevo, por destino |
| Trabajo de cada noche | base + docs nuevos desde el domingo (repetidos cada día) | base + **solo** docs nuevos desde el punto anterior |
| Trabajo del domingo | releer y reescribir todo | igual que cualquier noche |
| Copia al segundo destino | archivos `tar` grandes; si se corta, se repite completo | archivos chicos (≤5 MB); se reanuda donde quedó |
| Verificar integridad | releer cada `tar` | el nombre **es** el hash; se verifica por archivo |
| Un archivo dañado | arruina un `tar` y sus dependientes | afecta a un documento, y el segundo destino lo repone |
| Restaurar | 1 dump + 1 completo + 1 diferencial | 1 dump + los documentos que lista el manifiesto |
| Dependencias de un punto | el completo semanal del que cuelga | ninguna entre puntos: solo los archivos del almacén |

El "diferencial" que se aprobó sigue existiendo, pero en su forma más eficiente: cada punto solo agrega los
documentos que el almacén todavía no tiene. Y desaparece el completo semanal, que era el paso más caro.

Costo de B: muchos archivos chicos en el destino. En NTFS, exFAT, ext4 y carpetas SMB es normal (para 10,000
documentos son 10,000 archivos repartidos en 256 subcarpetas). Y se restaura con el CLI, no con un `tar xzf` a mano;
para no depender del CLI, cada punto lleva un `LEEME.txt` con el procedimiento manual (ver "Restauración manual").

### C. Herramienta externa de respaldo deduplicado (restic, borg)

Da deduplicación, verificación, limpieza y cifrado ya resueltos. Se descarta por ahora: es una dependencia nueva
(regla 10 de AGENTS.md), restaurar exigiría esa herramienta, y para una base de 300 KB más documentos inmutables, B
consigue lo mismo con código propio pequeño y comprobable. Si después se pide cifrado, restic es la primera opción a
evaluar.

### D. Respaldo físico incremental de PostgreSQL (`pg_basebackup --incremental` + WAL)

Se descarta: mucha complejidad y riesgo al restaurar para ahorrar segundos sobre una base de 300 KB.

**Decisión: B.**

## Diseño

### Estructura de un destino

```
<destino>/
  .tecnm-respaldos            marcador: id del repositorio (GUID) y versión del formato
  puntos/
    20261214-020000/
      manifiesto.json         lo que forma el punto (abajo)
      base.dump               pg_dump -Fc -Z zstd:3
      LEEME.txt               restauración manual
  almacen/
    3f/3fa2…e9                documento, nombrado por su SHA-256 sin extensión (2 primeros caracteres = subcarpeta)
  indice.json                 caché storageKey → (tamaño, fecha, sha256) para no releer documentos ya guardados
  .candado                    candado del destino (ver "Garantías")
  .tmp/                       escrituras a medias; nada aquí cuenta como respaldo
  historial.jsonl             una línea por corrida (hecho, sin cambios, pospuesto, error, verificación, prueba)
```

`.tecnm-respaldos` es la protección contra "la carpeta equivocada": el CLI **no escribe ni borra** en un destino sin
ese marcador o con un id de repositorio distinto. Al configurar un destino vacío, el CLI crea el marcador; si la
carpeta tiene otros archivos y no tiene marcador, pide confirmación y usa una subcarpeta `tecnm-respaldos/`.

### Manifiesto

```json
{
  "formato": 1,
  "punto": "20261214-020000",
  "tipo": "programado",               // programado | manual | previo-a-restaurar | previo-a-actualizar
  "creado": "2026-12-14T02:00:07-06:00",
  "versionCli": "…", "versionEsquema": "…",
  "base": { "archivo": "base.dump", "bytes": 307200, "sha256": "…",
            "ultimoAuditLogId": 48211, "documentosVigentes": 812 },
  "documentos": [ { "storageKey": "2026/12/…guid….pdf", "sha256": "3fa2…e9", "bytes": 182044 } ],
  "sha256Manifiesto": "…"              // hash del resto del manifiesto
}
```

- **Dependencias:** las de un punto son exactamente su `base.dump` y los archivos del almacén que lista. Ningún punto
  depende de otro punto.
- `ultimoAuditLogId` y `documentosVigentes` sirven para saltar corridas sin cambios y para la restauración de prueba.

### Cómo se toma un punto (consistencia)

1. Bloqueo de un solo respaldo a la vez (archivo de bloqueo en el destino principal; si otro corre, esta corrida se
   anota como "omitida: otro respaldo en curso").
2. **¿Hubo cambios?** Se compara el máximo `audit_log_id` y el conteo de `documents` con el último punto. Iguales →
   se anota "sin cambios" y termina, sin escribir nada. (Toda escritura de negocio pasa por `audit_log`, regla 13.)
3. **¿El servidor está ocupado?** Si la CPU supera el umbral (70 % por omisión), se pospone en tandas de 10 min hasta
   el máximo (1 h); al llegar al máximo corre de todos modos.
4. `pg_dump` dentro del contenedor `db` con `nice -n 19 ionice -c3`, a un archivo temporal en el destino principal.
5. **Después** del dump se consulta en la base la lista de documentos (`storage_key`, `size_bytes`) y se listan los
   archivos del contenedor `api` con tamaño y fecha. Cada documento cuyo `storageKey` ya está en `indice.json` con el
   mismo tamaño y fecha reutiliza su hash sin releerse; el resto se trae en **un solo** `tar` sin compresión por la
   tubería de `docker exec` (lectura con `System.Formats.Tar`, ya incluido en .NET) y se le calcula el SHA-256 al
   leerlo.
6. Todo se escribe en `.tmp/`, se fuerza a disco y se verifica antes de publicarse (ver "Garantías", punto 2).
   **Un punto existe solo cuando existe su `manifiesto.json`.**

### Segundo destino (sincronización)

- Después de cada punto, y en cada despertar de la tarea si hay algo pendiente, se sincroniza **todo** el destino
  principal hacia el segundo: puntos y almacén.
- Solo se copia lo que falta. Los archivos del almacén y los `base.dump` nunca cambian (el nombre es el hash o el
  punto), así que "falta" se decide por existencia y tamaño, sin comparar fechas (las fechas en carpetas de red no son
  confiables).
- **Orden:** primero los documentos y el `base.dump` del punto, al final su `manifiesto.json`. Igual que en el
  principal, un punto aparece en el segundo destino solo cuando ya está completo.
- Cada archivo se escribe a un nombre temporal y se renombra; el hash se calcula al leer el origen y se compara con
  el del manifiesto. Una copia cortada se reanuda en la siguiente corrida.
- **Desconectado** (USB fuera, red caída, marcador ausente): no es un error del respaldo. El punto queda "pendiente
  de copia", se reintenta en cada despertar, y el panel avisa si la copia lleva más de N días atrasada (2 por omisión).
- **Sin espacio:** antes de copiar se calcula lo que falta (bytes) más un margen del 10 %. Si no cabe, no se copia
  nada de esa tanda (no se llena el disco a medias) y se avisa. Nunca se borra nada del principal para hacer espacio
  en el segundo.
- La retención del segundo destino es la misma que la del principal, y su limpieza solo corre después de una
  sincronización completa.

### Retención y protección contra borrados

- Por omisión, abuelo-padre-hijo: **7 diarios, 4 semanales (el último de cada semana) y 6 mensuales (el último de
  cada mes)**, editables. Se conservan además todos los puntos de las últimas 48 h.
- **Nunca se borran:**
  - el punto más reciente que pasó una verificación completa,
  - el punto más reciente que pasó una restauración de prueba,
  - los puntos `previo-a-restaurar` y `previo-a-actualizar` de los últimos 30 días,
  - los puntos que el admin **fijó** desde el panel,
  - el punto que se está restaurando.
- **Limpieza en dos fases (marcar y barrer):** se borran los manifiestos de los puntos que salen; después se borra
  del almacén **solo** lo que ningún manifiesto restante nombra. Si leer cualquier manifiesto falla, la fase de
  barrido no corre (mejor guardar de más que borrar algo necesario).
- La limpieza solo toca archivos con el formato del CLI dentro de un destino con marcador.

### Verificación de integridad

- **Al escribir:** hash calculado durante la copia y comparado con el esperado (no se vuelve a leer).
- **Verificación completa** (semanal por omisión, mismo control de CPU): relee cada `base.dump` y cada archivo del
  almacén de cada destino y compara hashes; revisa que cada manifiesto tenga su `sha256Manifiesto` correcto y que
  todo lo que nombra exista.
- **Reparación:** un archivo dañado o faltante en un destino se repone desde el otro si allá está sano. Si no está
  sano en ningún lado, los puntos que lo necesitan se marcan **dañados** en el panel (no se borran).

### Restauración de prueba

- Periódica (semanal por omisión, de noche) y a pedido desde el panel.
- Levanta un contenedor **temporal** `postgres:18-alpine` (`--memory 256m --cpus 0.5`, sin puertos ni red externa),
  restaura el `base.dump` del punto más reciente, y comprueba:
  - que `pg_restore` termine sin errores,
  - que `max(audit_log_id)` y el conteo de `documents` coincidan con el manifiesto,
  - que cada documento que nombra la base esté en el almacén con su hash correcto.
- Borra el contenedor al terminar, también si falla. La base de producción no se toca.
- El resultado queda en el historial; el panel avisa si la última prueba falló o tiene más de 14 días.

### Restauración

- `tecnm restore` elige un **punto** (de cualquiera de los dos destinos; si el principal no está, el segundo).
- Antes de restaurar se toma un punto `previo-a-restaurar`, como hoy.
- Se verifican los hashes de lo que se va a usar **antes** de detener la API. Si algo no cuadra, no se restaura.
- Los documentos del manifiesto se preparan **primero** en `/data/documents.restaurando` (con su `storageKey`
  original). Después se restaura la base (el mismo script de una sola transacción de hoy). Solo si la base quedó bien
  se cambian las carpetas con dos renombrados (`documents` → `documents.anterior`, `documents.restaurando` →
  `documents`) y se borra la anterior. Si algo falla antes del cambio, la base y los documentos siguen como estaban.
- Después se aplican los scripts del esquema, como hoy.
- **Restauración manual (sin el CLI):** el `LEEME.txt` de cada punto explica `pg_restore` del `base.dump` y cómo
  copiar cada documento del almacén a su `storageKey` usando el manifiesto (incluye un script PowerShell/sh de pocas
  líneas).

### Destinos: discos externos y carpetas de red

- Se aceptan carpetas locales, discos externos (USB/exFAT/NTFS) y rutas UNC (`\\servidor\recurso\carpeta`).
- **Unidad de red mapeada** (`Z:\…`): el panel avisa que en la tarea programada puede no existir y propone la ruta UNC
  equivalente. Las credenciales del recurso compartido se guardan en el Administrador de credenciales de Windows
  (`cmdkey`), nunca en el JSON del CLI.
- **Disco USB que cambia de letra:** el marcador lleva el id del repositorio; si el destino no responde, el panel
  busca el marcador en las otras unidades y propone la nueva ruta (no la cambia sola).
- **Linux:** un punto de montaje sin el disco montado es una carpeta vacía del disco del sistema; como no tiene
  marcador, el CLI no escribe ahí.
- Nombres y tamaños compatibles con FAT32 y exFAT (nombres hex cortos, archivos de ≤5 MB salvo el dump).

### Configuración: `database/respaldos.json`

Sin versionar (como `.env.prod`); lo escriben el panel y `tecnm backup plan set`.

```json
{
  "activo": true,
  "nocturno": { "hora": "02:00", "dias": ["L","M","X","J","V","S","D"] },
  "puntosExtra": [],
  "retencion": { "horasTodo": 48, "diarios": 7, "semanales": 4, "mensuales": 6 },
  "destinos": {
    "principal": "database/backups",
    "segundo": null,
    "avisarCopiaAtrasadaDias": 2
  },
  "verificacionCompleta": { "dia": "D", "hora": "04:00" },
  "pruebaRestauracion": { "dia": "D", "hora": "04:30" },
  "recursos": { "prioridad": "baja", "cpuUmbralPct": 70, "posponerMaxMin": 60 }
}
```

Sin archivo, el CLI usa estos valores por omisión.

### Programación

Una sola tarea del Programador de tareas (y una línea de crontab en Linux) despierta **cada hora**
`tecnm backup run --scheduled`. El CLI lee el plan y hace lo que toque: punto, sincronización pendiente,
verificación, prueba de restauración o nada. Cambiar horarios no recrea la tarea. Se conservan los ajustes actuales
de la tarea (corre en batería, `StartWhenAvailable`, sesión del usuario).

### Panel

```
Respaldos ──────────────────────────────────────────────────────────
 Último punto: hoy 02:00 ✓  base 310 KB · +3 docs · 4 s
 Segundo destino: \\nas\tecnm ✓ al día       Última prueba: dom ✓
 Próximo: mañana 02:00 · verificación dom 04:00 · prueba dom 04:30
 Esta semana: 3 puntos · 4 sin cambios · CPU 21 s · +18 MB
 Espacio: principal 2.1 GB (libre 120 GB) · segundo 2.1 GB (libre 1.8 TB)

 1 Horario nocturno     02:00 · L M X J V S D
 2 Puntos extra         ninguno
 3 Retención            48 h todo · 7 diarios · 4 semanales · 6 mensuales
 4 Destinos             principal · segundo
 5 Verificación/prueba  dom 04:00 / dom 04:30
 6 Recursos             prioridad baja · CPU 70 % · posponer hasta 60 min

 R Respaldar ahora  H Historial  T Restaurar  V Verificar  X Prueba
 F Fijar punto      P Plan recomendado        D Pausar
```

- Horas y días se eligen en listas (`Ui.Choose`, casillas para días); destinos con validación al guardar (existe, se
  puede escribir, espacio libre, alcanza para una semana con el ritmo de las últimas 4).
- El historial muestra cada corrida: `✓ hecho`, `– sin cambios`, `⏸ pospuesto (CPU 85 %)`, `⚠ copia pendiente`,
  `✗ error` con el motivo.
- Avisos en `tecnm status` y en el tablero: sin punto en más de 26 h con cambios, copia atrasada, prueba fallida o
  vieja, punto dañado.

### Comandos directos

| Comando | Qué hace |
|---|---|
| `tecnm backup` | punto manual ahora (alias de `backup run`) |
| `tecnm backup run [--scheduled]` | lo que toque según el plan (la tarea usa `--scheduled`) |
| `tecnm backup list` | puntos de ambos destinos con su estado |
| `tecnm backup plan [show]` / `plan set …` | ver o cambiar el plan (`--json`) |
| `tecnm backup sync` | sincronizar al segundo destino ahora; queda en el historial y sale con 1 si no terminó o halló daño |
| `tecnm backup verify [--full]` | verificar los dos destinos (`--full` relee todo); sale con 1 si algo quedó dañado o un destino no se pudo revisar |
| `tecnm backup test-restore` | restauración de prueba ahora |
| `tecnm backup pin|unpin PUNTO` | fijar o soltar un punto |
| `tecnm restore --backup PUNTO --yes` | restaurar un punto |
| `tecnm schedule-backup` | crear o actualizar la tarea horaria |

### Respaldos del formato anterior

Los pares `tecnm-db-*.dump` y `tecnm-docs-*.tar.gz` de `database/backups/` se siguen listando como "formato anterior"
y se pueden restaurar con el camino actual. No cuentan en la retención nueva; salen solos con la regla vieja de 14.

## Garantías (revisión técnica)

Mecanismos elegidos por ser los más simples que cumplen; cada uno tiene su prueba de fallo en el plan.

### 1. La limpieza no puede borrar lo que usa un respaldo en curso

- **Candado por destino.** Toda operación que escribe o borra en un destino (punto, sincronización hacia él,
  limpieza, reparación, restauración) abre `<destino>/.candado` en exclusiva (`FileShare.None`; en Linux, .NET usa
  `flock`) y lo mantiene abierto mientras dura. Si el proceso muere, el sistema operativo suelta el candado: no hay
  candados huérfanos que alguien tenga que borrar. Si el candado está tomado, la operación espera hasta 10 min y luego
  se anota "omitida: destino ocupado".
- **Orden fijo:** primero el candado del principal y luego el del segundo, para que dos operaciones nunca se bloqueen
  entre sí.
- **Período de gracia como segunda red:** la limpieza solo borra archivos del almacén y de `.tmp/` que **ningún**
  manifiesto nombre **y** que tengan más de 24 h. Aunque un candado fallara (algunas carpetas de red no respetan los
  candados), un respaldo en curso escribe archivos recientes que la limpieza no toca.
- Si la limpieza no puede leer algún manifiesto, no borra nada del almacén (marcar y barrer, sección "Retención").

### 2. Un manifiesto solo se publica cuando todo está escrito y verificado

Orden de una publicación (en el principal y al sincronizar al segundo):
1. Cada archivo (dump, documento) se escribe en `.tmp/`, se fuerza a disco (`Flush(true)`) y se **relee** para
   comparar su SHA-256 con el esperado.
2. Ya verificado, se **renombra** a su lugar final (`almacen/…` o `puntos/<id>/base.dump`). En el mismo volumen, un
   renombrado es atómico: el archivo está completo o no está.
3. El manifiesto se escribe en `.tmp/`, se fuerza a disco, se relee y se valida (`sha256Manifiesto`, y que todo lo que
   nombra existe con su tamaño), y **al final** se renombra a `puntos/<id>/manifiesto.json`.
4. En Linux se fuerza también la carpeta a disco después de cada renombrado.

Releer solo cuesta los archivos nuevos de esa corrida. La verificación semanal relee todo.

### 3. Los documentos no cambian mientras se toma un punto (y si cambian, son contenido nuevo)

- **Por diseño no cambian:** son inmutables (regla 20) y cada uno tiene un nombre GUID que no se reutiliza.
- **La base manda:** el manifiesto lista los documentos que la base registra **después** del dump. Como el archivo se
  escribe antes del `COMMIT`, todo lo que nombra el dump existe en disco. Los archivos de transacciones que no
  terminaron no entran.
- **Protección contra un cambio a mitad de lectura:** el tamaño y la fecha que trae el encabezado del `tar` se
  comparan con los que se listaron antes de traerlo, y el tamaño también con `size_bytes` de la base. Si no
  coinciden, se reintenta ese archivo una vez. Si sigue cambiando, el punto **no se publica** y la corrida falla con
  el nombre del archivo.
- **Contenido nuevo:** si un documento cambió fuera del sistema (otro tamaño o fecha que en `indice.json`), se
  vuelve a leer y su hash nuevo lo convierte en otro archivo del almacén. Los puntos anteriores siguen apuntando al
  contenido viejo, que no se toca. El historial lo anota como "documento modificado fuera del sistema".

### 4. Cada destino restaura solo

- Cada destino tiene su propio marcador, almacén, manifiestos y `LEEME.txt`. La sincronización copia los archivos de
  un punto **antes** que su manifiesto, así que un punto visible en el segundo destino está completo ahí.
- Restaurar lee **un solo** destino de principio a fin: no mezcla archivos de los dos.
- `indice.json` es solo una caché del principal: si se pierde, la siguiente corrida relee los documentos. No hace
  falta para restaurar.
- Restaurar en un servidor nuevo requiere instalar primero (`tecnm install`); `.env.prod` y los certificados no van en
  el respaldo (no objetivo).

### 5. Interrupciones (apagón, USB fuera, error de escritura, proceso cerrado)

| Etapa interrumpida | Qué queda | Qué pasa después |
|---|---|---|
| `pg_dump` | dump a medias en `.tmp/` | no hay manifiesto: no hay punto; la limpieza borra `.tmp/` después de 24 h |
| Copia de documentos | archivos en `.tmp/` y algunos ya renombrados al almacén | los renombrados están completos y verificados: la siguiente corrida los reutiliza |
| Escritura del manifiesto | `.tmp/manifiesto` o nada | el renombrado es atómico: hay punto completo o no hay punto |
| Sincronización (USB o red se cae) | archivos completos en el segundo, temporales | el punto sigue "pendiente de copia"; se reanuda donde quedó |
| Error de escritura (disco lleno o dañado) | excepción en ese archivo | se aborta la operación en ese destino sin publicar; el otro destino no se afecta |
| Limpieza | manifiestos borrados, almacén sin barrer | la siguiente limpieza termina de barrer; nunca se borra un archivo que un manifiesto restante nombre |
| Restauración | carpeta `documents.restaurando` o base sin cambiar | la base se restaura en una sola transacción; las carpetas se cambian solo al final |
| Apagón con caché de escritura del disco | un archivo renombrado con contenido incompleto | al arrancar, cada corrida valida los manifiestos de los últimos 2 puntos (lectura y hash del manifiesto); la verificación semanal encuentra el resto y lo repara desde el otro destino |

- El historial (`historial.jsonl`) ignora una última línea incompleta. `respaldos.json` y `indice.json` se escriben
  a un temporal y se renombran.
- Si el proceso muere, el candado se suelta solo (punto 1).

### 6. La reparación nunca propaga archivos dañados

- Un archivo solo se copia a otro destino (sincronización o reparación) si **el hash que se calcula al leerlo**
  coincide con el esperado: el nombre, para el almacén; el manifiesto, para el dump; `sha256Manifiesto`, para el
  manifiesto.
- Si el origen no coincide, no se copia: se marca dañado en ese destino y se intenta repararlo **desde** el otro, con
  la misma regla.
- Un archivo dañado en el destino no se sobrescribe sin más: se mueve a `cuarentena/` (para diagnóstico; la limpieza
  lo borra después de 30 días) y se escribe la copia buena con el procedimiento del punto 2.
- Si ningún destino tiene una copia sana, no se inventa nada: los puntos que lo necesitan quedan **dañados** en el
  panel y en `tecnm status`.

## Lo que decide el implementador

- La forma de medir la CPU del servidor desde el CLI en Windows y en Linux.
- Si la copia del almacén se hace con `docker cp` o con un `tar` sin compresión por la tubería de `docker exec`.
- La división en archivos de código dentro de `backend/tools/TecnmCli`, siguiendo el estilo de `Deployment*.cs`.
- Los textos exactos del panel.

## Verificación esperada

Además de las pruebas de funcionamiento normal, el plan incluye **pruebas de fallos reales** (ver el plan).

- Tests de la lógica pura (plan → qué toca a esta hora, retención y protección, marcar y barrer, decisión de
  sincronización, manifiesto y hashes) en `CliDeployLogicTests` o un archivo hermano.
- Prueba real: punto, sincronización a una USB y a una carpeta de red, desconectar a mitad de la copia, llenar el
  destino, dañar un archivo y verificar que se repara, prueba de restauración y restauración real en el sandbox.
