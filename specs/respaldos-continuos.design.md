# Respaldos continuos: volver a un minuto exacto (diseño)

Estado: **programado y probado en una instalación aislada; apagado en producción** (2026-12-15).
Diagramas: `docs/presentacion/06-respaldos.html` (flujo) y `docs/presentacion/07-respaldos-tecnico.html` (patrones y componentes). Pruebas de fallos: `odd/tasks/respaldos-fallos.md`. Amplía `specs/respaldos-programados.design.md`, que dejó
la recuperación a un instante exacto fuera de alcance porque la base pesaba ~300 KB.

## Objetivo

- Perder como máximo unos **5 minutos** de capturas (hoy, hasta un día).
- Volver a una **fecha y hora** elegidas, por ejemplo justo antes de un borrado por error.
- Conservar los puntos actuales tal como están: no dependen de ninguna cadena y sirven para cambiar de versión de
  PostgreSQL.

**Fuera de alcance:** réplica en otro servidor, cifrado y nube.

**Límite que no se puede evitar:** si se pierde el disco, solo queda lo que llegó al segundo destino. Sin segundo
destino, lo continuo protege de errores de personas y de daños en la base, no de perder el disco.

## Ensayo que sustenta el diseño

Contenedores desechables `postgres:18-alpine`, copia de la base de desarrollo (220 MB, 100,018 activos):

| Medición | Resultado |
|---|---|
| Completo (`pg_basebackup`, zstd) | 27 MB, 2 s |
| Diferencial tras 2,500 filas cambiadas | 2.7 MB, 2 s |
| Segmento de WAL casi vacío, comprimido | 16 KB (en disco ocupa 16 MB sin comprimir) |
| Volver a un instante anterior a borrar 102,601 comentarios | Regresaron todos; base lista en 6 s, `pg_dump` en 1 s |
| Falta un segmento intermedio | PostgreSQL se niega a abrir: `recovery ended before configured recovery target was reached` |
| Diferencial combinado con otro completo | `pg_combinebackup` lo rechaza |
| El archivado falla | La base sigue aceptando cambios y `pg_stat_archiver.failed_count` sube |

## Enfoques

| Enfoque | Decisión |
|---|---|
| **A. Herramientas de PostgreSQL + el CLI copia a los destinos** | **Elegido.** Sin dependencias nuevas; reutiliza marcador, hashes, cuarentena y candados |
| B. Contenedor con `pg_receivewal` escribiendo en el destino | Docker Desktop no monta con fiabilidad una USB que se desconecta ni una carpeta de red |
| C. pgBackRest o WAL-G | Maduros, pero son una dependencia nueva, piden imagen propia y tienen el mismo problema para llegar a la USB |

## Cómo funciona

1. PostgreSQL archiva cada segmento del WAL, comprimido, en una carpeta de **tránsito** dentro de su propio volumen.
2. Cada 5 minutos `tecnm backup continuo run --scheduled` hace un **ciclo**:
   1. `pg_switch_wal()`, para cerrar el segmento en curso. Sin esto la pérdida sería de hasta 10 minutos: 5 de
      PostgreSQL más 5 de la copia.
   2. Copia los segmentos nuevos a cada destino, con hash.
   3. Copia al almacén los documentos nuevos.
   4. Anota el ciclo. Solo un ciclo anotado cuenta como recuperable.
   5. Borra del tránsito lo que ya está en el principal.
3. Domingo: completo nuevo, que abre una **cadena**. Las demás noches: diferencial contra ese completo.

### Configuración de PostgreSQL

`archive_mode=on`, `summarize_wal=on` y `archive_command` con `database/archivar-wal.sh`, montado en solo lectura. El
script siempre sale con 0: si fallara, PostgreSQL guardaría WAL sin límite. No se usa `archive_timeout`: el ciclo ya
cierra el segmento. Mientras no exista la carpeta de tránsito (`tecnm backup continuo on` la crea) no se guarda nada.
Activarlo exige **reiniciar una vez la base** (unos segundos, con `tecnm update`).

### Estructura en cada destino

```
continuo/
  <cadena>/                    20261220-020000
    cadena.json                sellado: identificador del clúster, completo y diferenciales con sus hashes
    completo.tar.zst           pg_basebackup, con su backup_manifest dentro
    diferencial-<fecha>.tar.zst
    wal/                       segmentos comprimidos
    ciclos.jsonl               por ciclo: hora, segmentos y documentos (storageKey, sha256)
  estado.json                  última corrida; de aquí salen los avisos
almacen/                       el mismo de los puntos; los documentos no se duplican
```

`ciclos.jsonl` solo crece: volver a sellar un manifiesto completo cada 5 minutos multiplicaría escrituras. Una línea a
medias por un corte se descarta y el ciclo se repite.

## Restaurar a una fecha y hora

`tecnm restore --hasta "2026-12-21 11:31" --yes`

1. Elige la cadena y el último diferencial anterior a esa hora, y comprueba hashes y que no falte ningún segmento.
2. Reconstruye en un **contenedor temporal sin red**: `pg_verifybackup`, `pg_combinebackup` y avance hasta la hora.
3. Saca de ahí un `pg_dump` y arma un **punto normal**, de tipo `reconstruido`, con sus documentos del almacén.
4. Restaura ese punto por el camino que ya existe y ya está probado, con su respaldo de seguridad previo.

Producción no se toca hasta el paso 4, y nunca se reemplazan los archivos internos de PostgreSQL. Por eso la cadena
**no se rompe** al restaurar.

Un punto `reconstruido` se conserva 30 días y no cuenta como "el último del día": trae datos viejos con fecha de hoy.
Si un diferencial está dañado se usa el anterior o solo el completo, con más WAL.

`tecnm backup reconstruir --hasta …` llega hasta el paso 3: sirve para revisar sin restaurar.

## Garantías

| Riesgo | Regla |
|---|---|
| La copia se detiene y el tránsito llena el disco | Tope de tránsito (5 GB por omisión). Al llegar, se deja de guardar WAL, la cadena se marca `cortada`, hay alerta y el siguiente ciclo abre otra con un completo. **La base nunca se detiene por culpa del respaldo** |
| Falta un segmento | Se detecta en el ciclo por la secuencia de nombres. Se puede volver a cualquier hora **anterior** al hueco; se abre cadena nueva |
| La limpieza borra algo necesario | La cadena se borra entera o nada. Nunca la vigente ni la última sana. Los documentos de `ciclos.jsonl` cuentan como usados; si no se puede leer uno, no se borra nada del almacén |
| Espera por una verificación larga | Lo continuo usa su propio candado. Solo la limpieza toma los dos |
| Segundo destino ausente | El ciclo termina en el principal y queda `pendiente`; al volver, copia lo que falta. Si el principal también falta, el tránsito espera |
| Base recreada o de otra versión | `cadena.json` guarda el identificador del clúster; si cambia, cadena nueva |
| Reloj o zona horaria | Las horas se guardan en UTC y se piden y muestran en hora local |

La copia incluye todo el clúster, también los hashes de contraseñas de los usuarios de PostgreSQL, y no va cifrada:
el acceso a los destinos debe cuidarse igual que hoy.

## Retención y espacio

Por omisión se puede volver a cualquier minuto de los **últimos 7 días**; más atrás quedan los puntos. Eso conserva la
cadena vigente y la anterior.

Con la base del ensayo, una cadena semanal ocupa el completo (27 MB), seis diferenciales y el WAL: ~5 MB diarios sin
actividad (288 segmentos de 16 KB) más lo que se capture. **La actividad real no está medida**; el panel mostrará el
consumo por día.

## Cambios en lo que ya existe

| Pieza | Cambio |
|---|---|
| `Retention` | Respetar los documentos de las cadenas y borrar cadenas vencidas |
| `Syncer`, `Verifier`, `TestRestorer` | Conocer `continuo/`; la prueba semanal reconstruye una hora al azar de los últimos 7 días |
| `Manifest` | Tipo nuevo `reconstruido`; el formato no cambia y los puntos anteriores siguen sirviendo |
| `BackupPlan` | Sección `continuo`: activo, días (7), tope de tránsito. También la frecuencia (1, 2, 5, 10, 15, 30 o 60 min; 5 por omisión), el día del completo y las noches con diferencial: `tecnm backup continuo set` o el panel (C). **Apagado por omisión** hasta activarlo |
| Panel (menú P) | Opción «Continuo», restaurar por fecha y hora, y línea «Se puede volver a: desde … hasta …» |
| `tecnm status` | Avisos: más de 15 min sin guardar, o dos ciclos si corre más espaciado (con la causa), cadena cortada en el último día y prueba fallida. El tránsito al 50 % no se avisa aparte: solo crece si faltan ciclos, y eso ya avisa |
| Tarea programada | Una segunda, cada 5 minutos, por `conhost --headless`: comprobado que no abre ventana. Las dos trabajan en la carpeta de su clon aunque `TECNM_ROOT` apunte a otro |

## Pruebas

- **Unitarias:** huecos en la secuencia, elección de cadena y diferencial, retención por cadena, línea a medias.
- **Integración con Docker:** volver antes de un borrado, documentos a esa hora, hueco, diferencial de otra cadena, tope.
- **Fallos reales,** como el Task 11: proceso cortado en cada paso, unidad ausente varias horas, red caída, disco lleno.
- **Carga:** latencia de la API durante el completo y los ciclos, con los datos del sandbox.

## Etapas

1. Configuración de PostgreSQL, script de archivado con tope y lectura de su estado.
2. Cadenas: completo, diferencial, ciclo y `cadena.json`.
3. Limpieza, segundo destino y verificación.
4. Reconstruir y restaurar por fecha y hora.
5. Plan, panel, avisos y tarea de 5 minutos.
6. Pruebas de fallos. Solo después se activa en producción.

## Decisiones aprobadas

1. Volver a cualquier minuto de los últimos **7 días**.
2. Ciclo cada **5 minutos** por omisión; quien administra lo cambia.
3. Si el respaldo se atasca, **se sacrifica la cadena y no la base**.
4. Completo el domingo y diferencial las demás noches, a la hora del punto nocturno.
