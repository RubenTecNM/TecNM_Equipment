<div align="center">

# TecNM Assets Management

**Sabe qué equipos hay, dónde están, quién los tiene y en qué estado, sin hojas de Excel.**

Inventario y mesa de ayuda para los activos tecnológicos del Tecnológico Nacional de México:
de la compra a la baja formal, con registro de cada cambio.

![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)
![Vue 3](https://img.shields.io/badge/Vue-3-42b883?logo=vuedotjs&logoColor=white)
![PostgreSQL 18](https://img.shields.io/badge/PostgreSQL-18-4169E1?logo=postgresql&logoColor=white)
![Docker](https://img.shields.io/badge/Docker-Compose-2496ED?logo=docker&logoColor=white)
![Tailwind 4](https://img.shields.io/badge/Tailwind-4-06B6D4?logo=tailwindcss&logoColor=white)

[Instalar](#instalación-en-5-minutos) ·
[Pantallas](#las-pantallas) ·
[Cómo funciona](#cómo-funciona) ·
[El comando `tecnm`](#el-comando-tecnm) ·
[Respaldos](#respaldos) ·
[Desarrollo](#desarrollo) ·
[Seguridad](#seguridad) ·
[Si algo falla](#si-algo-no-funciona)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/imagenes/app-inicio-oscuro.png">
  <img src="docs/imagenes/app-inicio-claro.png" alt="Inicio: equipos por estado, lo que requiere atención y accesos a las tareas más comunes" width="900">
</picture>

</div>

> **En desarrollo (diciembre de 2026).** Falta probar el acceso con el LoginControl real y la instalación en un servidor
> Linux físico. Los datos de las capturas son ficticios. Usa una sola copia del repositorio por equipo.

---

## Instalación en 5 minutos

Necesitas **Docker** (con Compose) y **Git**. Nada más: el comando `tecnm` se compila dentro de un contenedor.

```powershell
# Windows (PowerShell)
git clone https://github.com/Oscar-Campos-Soria/tecnm-inventario tecnm-inventario
cd tecnm-inventario
powershell -ExecutionPolicy Bypass -File database\instalar.ps1 -HostName localhost
```

```bash
# Linux / macOS (Bash)
git clone https://github.com/Oscar-Campos-Soria/tecnm-inventario tecnm-inventario
cd tecnm-inventario
bash database/instalar.sh --host localhost
```

El instalador hace todo sin pedirte datos de acceso; esos se capturan [después de instalar](#después-de-instalar-el-acceso)
(todos entran por LoginControl; la única contraseña local es la del administrador, y es opcional):

1. Revisa Docker y compila el comando `tecnm`.
2. Genera secretos aleatorios y un certificado HTTPS con una CA propia.
3. Levanta la base de datos, la API y las pantallas, y aplica el esquema.
4. **Programa los respaldos** (una tarea que despierta cada hora y sigue el plan; por omisión, un punto a las 02:00).

Al terminar entra a **https://localhost:6010**. *(Este camino es para usar o desplegar el sistema. Si vas a
programar, ve a [Desarrollo](#desarrollo): ahí no necesitas esta instalación.)* En un servidor, cambia `localhost` por su IP o nombre
(`-HostName <IP-o-nombre>` en Windows, `--host <IP-o-nombre>` en Linux). Volver a ejecutar el instalador es seguro.

> El instalador de Linux se probó completo en Ubuntu 24.04 dentro de un contenedor aislado (instalar, respaldar,
> restaurar, actualizar y volver solo tras reiniciar). Falta probarlo en un servidor físico.

### Después de instalar: el acceso

Mientras no conectes LoginControl se entra desde el servidor (`tecnm` → **E) Acceso al sistema**) o, desde cualquier equipo, con
la contraseña del administrador local: créala con `tecnm admin password` (o **8) Administradores**). Esa contraseña también
sirve si LoginControl se cae, y solo mientras no responda.
El acceso desde el servidor se bloquea al conectar LoginControl, y la sección Administración pasa a pedir su contraseña.

Para que entren los demás, registra el sitio (`https://<host>:6010`) en LoginControl y captura lo que te entregue, más
los correos de quienes administran, en `tecnm` → **V) Editar configuración** (lo valida y lo aplica). A mano, en
`database/.env.prod`:

```env
LOGINCONTROL_BASE_URL=https://<LoginControl>
LOGINCONTROL_MODULE_ID=<id del módulo>
LOGINCONTROL_API_KEY=<clave del módulo>
ADMIN_EMAILS=<correo institucional>,<otro>
```

Si lo editaste a mano, aplícalo con `tecnm start` (no `restart`, que no relee el archivo). `tecnm admin` muestra lo que falte.
`ALLOWED_EMAIL_DOMAINS` ya viene con los dos dominios institucionales.

---

## Las pantallas

<table>
<tr>
<td width="50%"><img src="docs/imagenes/app-activos-claro.png" alt="Listado de activos con filtros por estado, tipo y ubicación"><br><b>Activos.</b> Filtra por estado, tipo o ubicación, e imprime etiquetas QR.</td>
<td width="50%"><img src="docs/imagenes/app-activo-claro.png" alt="Ficha de un activo con su estado, responsable, mantenimiento y datos generales"><br><b>Ficha del equipo.</b> Quién lo tiene, dónde está y todo su historial.</td>
</tr>
<tr>
<td><img src="docs/imagenes/app-tickets-claro.png" alt="Bandeja de tickets ordenada por prioridad y antigüedad"><br><b>Tickets.</b> Lo urgente arriba; a igual prioridad, lo más antiguo primero.</td>
<td><img src="docs/imagenes/app-mantenimiento-claro.png" alt="Calendario de mantenimientos vencidos y próximos"><br><b>Mantenimiento.</b> Lo vencido y lo que viene, sin hojas aparte.</td>
</tr>
</table>

También funciona en el celular y en modo oscuro:

<p align="center"><img src="docs/imagenes/app-celular.png" alt="Inicio, activos y mantenimiento en un celular" width="760"></p>

---

## Qué hace

| Módulo | Qué resuelve |
| --- | --- |
| **Activos** | Listado con búsqueda y filtros, ficha completa y máquina de estados: `DISPONIBLE`, `ASIGNADO`, `EN_MANTENIMIENTO`, `CON_FALLA`, `DADO_DE_BAJA` |
| **Ubicaciones** | Mapa por edificio y árbol (edificio, piso, laboratorio…) con los activos de cada lugar y sus sububicaciones |
| **Movimientos y asignaciones** | Reubicar un equipo, asignarlo o devolverlo, con historial |
| **Incidentes** | Fallas con técnico, diagnóstico, reparación y línea de tiempo; liberan el activo al cerrarse |
| **Tickets** | Mesa de ayuda: cada usuario pide soporte y sigue su solicitud; el técnico la atiende o la convierte en incidente |
| **Mantenimiento** | Preventivo y correctivo: programar, iniciar, completar o cancelar, registro retroactivo y calendario de vencidos |
| **Bajas** | Baja formal con motivo, folio y dictamen; acta en PDF y subida del acta firmada |
| **Carga masiva** | Altas desde Excel o CSV en dos pasos (revisar y confirmar), todo o nada |
| **Levantamiento físico** | Conteos por ubicación con escaneo y conciliación de diferencias |
| **Software y licencias** | Programas, licencias por máquina e instalaciones con historial de versiones |
| **Componentes** | RAM, disco y demás piezas de cada equipo, con historial de reemplazos; se cambian solo en mantenimiento |
| **Vale de resguardo** | Cada asignación genera un vale en PDF que el resguardante firma dibujando (en persona o desde su cuenta) o en papel y se sube escaneado; cambios de piezas en mantenimiento piden firmar de nuevo |
| **Adquisiciones** | Proveedores, compras y garantías |
| **Documentos** | Evidencias (PDF, JPG, PNG; máx. 5 MB) en incidentes, tickets, mantenimientos, bajas y compras |
| **Etiquetas QR** | Hoja carta en PDF con las etiquetas de los activos seleccionados |
| **Reportes y dashboard** | Inventario, ubicaciones, incidentes, mantenimientos y licencias en Excel y PDF; alertas de vencidos |
| **Historial** | Bitácora de auditoría y línea de tiempo por activo |
| **Usuarios** | El administrador asigna el rol Técnico; las cuentas nacen al entrar por LoginControl y los administradores salen de `ADMIN_EMAILS` |
| **Avisos en vivo** | Campana y recuadro al momento, según el rol: ticket nuevo o asignado, mantenimiento vencido, vale por firmar, garantía por vencer. También como aviso de Windows si lo permites |
| **Avisos por correo** *(opcional)* | Correos de tickets (nuevo, comentario, resuelto) por SMTP. Apagado por defecto (`MAIL_ENABLED=false`; `tecnm mail setup`) |
| **Asistente IA** *(opcional)* | "Pregúntale" y conversión de archivos a la carga masiva. Apagado por defecto |

---

## Cómo funciona

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/imagenes/arquitectura-dark.svg">
  <img src="docs/imagenes/arquitectura-light.svg" alt="Arquitectura: las pantallas pasan por nginx y la cadena de seguridad hasta los módulos, que escriben en PostgreSQL; avisos en vivo, asistente, tareas de fondo y el CLI alrededor" width="100%">
</picture>

El recorrido de un cambio, siguiendo las flechas verdes:

1. La pantalla manda la petición por HTTPS a **nginx**, el único contenedor con puertos publicados.
2. La **cadena de seguridad** revisa sesión, CSRF, límite de intentos y permiso. Sin permiso responde 403.
3. El **módulo** valida los datos y aplica las reglas de negocio.
4. El cambio y su registro en `audit_log` se guardan en **una sola transacción**: entran los dos o ninguno.
5. Ya guardado, las personas interesadas reciben un **aviso en vivo**.

### Puertos

| Puerto | Qué es | Quién lo ve |
| --- | --- | --- |
| `6010` | Pantallas | La red |
| `6011` | API, a través de nginx | La red |
| Base de datos | PostgreSQL 18 | Nadie, salvo que le des puerto: solo en `127.0.0.1` |

Se cambian con `tecnm ports`. El comando revisa el rango (1024-65535), que no se repitan y que estén libres.

### Vida de un equipo

```mermaid
stateDiagram-v2
    direction LR
    [*] --> DISPONIBLE: alta
    DISPONIBLE --> ASIGNADO: asignar
    ASIGNADO --> DISPONIBLE: devolver
    DISPONIBLE --> CON_FALLA: incidente
    ASIGNADO --> CON_FALLA: incidente
    CON_FALLA --> EN_MANTENIMIENTO: reparar
    DISPONIBLE --> EN_MANTENIMIENTO: mantenimiento
    ASIGNADO --> EN_MANTENIMIENTO: mantenimiento
    EN_MANTENIMIENTO --> DISPONIBLE: listo
    EN_MANTENIMIENTO --> ASIGNADO: listo, sigue asignado
    EN_MANTENIMIENTO --> CON_FALLA: sigue fallando
    DADO_DE_BAJA --> [*]
```

A `DADO_DE_BAJA` se llega desde cualquier estado con un motivo, y ya no hay regreso. Un mantenimiento tiene su propio ciclo:

```mermaid
stateDiagram-v2
    direction LR
    [*] --> PROGRAMADO: programar
    [*] --> EN_CURSO: iniciar ahora
    [*] --> COMPLETADO: registrar uno ya hecho
    PROGRAMADO --> EN_CURSO: iniciar
    EN_CURSO --> COMPLETADO: completar
    PROGRAMADO --> CANCELADO: cancelar
    EN_CURSO --> CANCELADO: cancelar
```

Solo puede haber un mantenimiento en curso por equipo. Detalle:
[`maintenance.spec.md`](backend/Modules/Maintenance/specs/maintenance.spec.md).

### Base de datos

57 tablas en tercera forma normal. Cada tabla de negocio guarda quién y cuándo creó, cambió o borró el registro, y un número de
versión para que dos personas no se pisen los cambios. Nada se borra físicamente. Una prueba automática lo revisa en
cada base nueva.

<details>
<summary><b>Ver el diagrama completo (ER)</b></summary>

[![Diagrama entidad-relación de las 57 tablas, agrupadas por tema](docs/imagenes/base-de-datos.svg)](docs/imagenes/base-de-datos.svg)

Haz clic para abrirlo en grande. "+ auditoría" resume los 9 campos que se repiten en cada tabla.

</details>

### Con qué está hecho

| Capa | Tecnología |
| --- | --- |
| Backend | C#, .NET 10, ASP.NET Core, EF Core (database-first), FluentValidation, SignalR, ClosedXML, QuestPDF, QRCoder, PdfPig |
| Frontend | Vue 3 (`<script setup lang="ts">`), TypeScript, Vite, Tailwind CSS 4, vue-router |
| Datos | PostgreSQL 18 en Docker; `database.sql` es el esquema autoritativo |
| IA *(opcional)* | OmniRoute con proveedores externos. Sin modelo local: no hace falta tarjeta de video |
| Acceso | LoginControl, cookies HttpOnly con CSRF y permisos resueltos en el servidor |

El backend va por módulos: `Modules/<Modulo>/` tiene su Controller (delgado), Service, DTOs, Validators y `specs/`.
Más detalle: [`BACKEND_ARCHITECTURE.md`](BACKEND_ARCHITECTURE.md) y [`FRONTEND_ARCHITECTURE.md`](FRONTEND_ARCHITECTURE.md).

---

## El comando `tecnm`

Todo el servidor se administra desde aquí. Abre una terminal nueva y escribe `tecnm`:

<p align="center"><img src="docs/imagenes/cli-menu.png" alt="Menú de tecnm: opciones a la izquierda; a la derecha, el estado de cada servicio y la explicación de la opción elegida" width="100%"></p>

Muévete con ↑↓ y Enter, o pulsa la letra de la opción. Cada opción dice qué hace y su comando directo; las rojas
interrumpen el servicio o reemplazan datos, y piden confirmación.

### Todos los comandos

**Servicio**

| Comando | Qué hace |
| --- | --- |
| `tecnm` o `tecnm menu` | Abre el menú |
| `tecnm status` | Contenedores, salud, direcciones, certificado, respaldos e IA. Sale con `1` si no está en línea |
| `tecnm start` · `stop` · `restart` | Inicia, detiene o reinicia el sistema |
| `tecnm logs --tail 200` | Últimas líneas de la API y la web (80 si no indicas) |
| `tecnm help` | Todos los comandos, en la terminal |

**Instalar y actualizar**

| Comando | Qué hace |
| --- | --- |
| `tecnm install --host <IP-o-nombre>` | Primera instalación. Acepta `--admin-emails` y `--domains` |
| `tecnm update --yes` | [Respalda, reconstruye y reinicia](#actualizar) con el código de la carpeta |
| `tecnm ports` | Muestra los puertos |
| `tecnm ports set --web 6010 --api 6011 --db 5435 --yes` | Los cambia; `--db off` deja la base sin publicar |
| `tecnm cert` | Para quién es el certificado y cuándo vence |
| `tecnm cert trust` | Confía en él en este equipo (Windows) |
| `tecnm cert renew --yes` · `tecnm cert help` | Lo regenera · cómo instalarlo en otros equipos |

**Quién entra**

| Comando | Qué hace |
| --- | --- |
| `tecnm admin` | Muestra los administradores y los dominios de correo permitidos |
| `tecnm admin --admin-emails a@x.mx,b@x.mx --domains x.mx` | Los cambia; aplica en el siguiente inicio de sesión |
| `tecnm admin password` | Crea la contraseña del administrador local (mínimo 12 caracteres) |
| `tecnm admin password remove --yes` | La quita |

**Respaldos** ([cómo funcionan](#respaldos))

| Comando | Qué hace |
| --- | --- |
| `tecnm backup` | Saca un respaldo ahora y lo copia al segundo destino |
| `tecnm backup list` | Lista los puntos y en qué destino están |
| `tecnm backup run` | Respalda solo si hubo cambios; `--force`, siempre; `--scheduled`, lo que toque según el plan |
| `tecnm backup plan` | Muestra el plan |
| `tecnm backup plan set …` | Lo cambia: `--hora` `--dias` `--extra` `--diarios` `--semanales` `--mensuales` `--principal` `--segundo` `--cpu` `--posponer` `--prioridad` |
| `tecnm backup init` | Prepara un destino nuevo, por ejemplo un disco recién puesto |
| `tecnm backup sync` | Copia al segundo destino lo que le falte |
| `tecnm backup verify` | Revisa los dos destinos y repara uno con el otro; `--full` relee cada archivo |
| `tecnm backup test-restore` | Restaura el último punto en un contenedor temporal. Producción no se toca |
| `tecnm backup pin <punto>` · `unpin <punto>` | Protege un punto de la limpieza, o lo suelta |
| `tecnm backup continuo` | Estado del respaldo continuo |
| `tecnm backup continuo on` · `off` · `run` | Lo enciende, lo apaga o guarda en este momento |
| `tecnm backup continuo set …` | Lo ajusta: `--cada` `--dias` `--completo` `--diferencial` `--tope` |
| `tecnm backup reconstruir --hasta "AAAA-MM-DD HH:MM"` | Arma un punto con los datos de esa hora, sin tocar producción |
| `tecnm restore --backup <punto> --yes` | **Reemplaza todos los datos** por los de un punto |
| `tecnm restore --hasta "AAAA-MM-DD HH:MM" --yes` | **Reemplaza todos los datos** por los que había a esa hora |
| `tecnm schedule-backup` | Programa la tarea automática. El instalador ya lo hace |

**Asistente y correo** (opcionales)

| Comando | Qué hace |
| --- | --- |
| `tecnm ai install` · `status` · `test` · `disable` | Enciende, revisa, prueba o apaga el asistente |
| `tecnm ai keys list` · `add <proveedor>` · `remove <proveedor>` | Claves de los proveedores de IA |
| `tecnm tecsito` | Platica con Tecsito en la terminal (Esc para salir) |
| `tecnm mail setup` · `mail test <correo>` · `mail disable` | Avisos por correo (SMTP) |

**Desarrollo**

| Comando | Qué hace |
| --- | --- |
| `tecnm sandbox` | Base, API y pantallas de desarrollo en tu equipo |
| `tecnm sandbox urls` | Direcciones para entrar como administrador y como usuario general |
| `tecnm sandbox seed --count 1000` | Carga datos ficticios (100,000 de cada tipo si no indicas) |
| `tecnm sandbox data` · `tecnm sandbox clear --yes` | Los cuenta · los borra |

### Para scripts

Con `--json` la respuesta es un solo objeto JSON. Los códigos de salida no cambian:

| Código | Significa |
| --- | --- |
| `0` | Bien |
| `1` | Falló |
| `2` | Comando mal escrito |
| `3` | Falta confirmar con `--yes` |
| `4` | Falta un requisito: Docker o la instalación |

Especificación completa: [`specs/deployment.spec.md`](specs/deployment.spec.md).

### Actualizar

```bash
git pull
tecnm update --yes
```

```mermaid
flowchart LR
    A[Respalda] -->|bien| B[Construye la versión nueva]
    A -->|falla| X([No se actualiza])
    B -->|bien| C[Detiene la API]
    B -->|falla| Y([Sigue la versión anterior])
    C --> D[Pone al día la base]
    D -->|bien| E[Arranca la versión nueva]
    D -->|falla| Z([Vuelve a arrancar la API anterior])
    E --> F[Revisa la salud y los documentos]
```

La versión nueva se construye con el sistema encendido; el servicio se corta solo durante el cambio. El respaldo
previo queda en la lista por si hay que regresar. Si cambió el propio comando `tecnm`,
ciérralo y vuelve a ejecutar el instalador: conserva tus datos y tu configuración.

---

## Respaldos

Hay dos tipos y se complementan:

| | **Puntos** | **Continuo** |
| --- | --- | --- |
| Qué guarda | Una copia completa: base de datos y documentos | Los cambios de la base, cada pocos minutos |
| Para qué | Volver a un respaldo concreto | Volver a una fecha y hora |
| De inicio | Encendido, diario a las 02:00 | Apagado. Al encenderlo: cada 5 minutos, 7 días |
| Se conserva | 48 horas de todo, 7 diarios, 4 semanales y 6 mensuales | Los días que elijas, de 1 a 60 |

<p align="center"><img src="docs/imagenes/cli-respaldos.png" alt="Panel de respaldos: plan, acciones, último punto, segundo destino, última prueba y espacio" width="100%"></p>

Todo se maneja en el panel (`tecnm` y la letra **P**). Cada domingo el sistema revisa los archivos y hace
una **restauración de prueba** en un contenedor aparte. Si algo se atrasa o falla, `tecnm status` lo avisa.

> [!IMPORTANT]
> **Pon un segundo destino fuera del servidor** (disco externo o carpeta de red). Si el disco del servidor se daña, es la
> única copia que queda. Docker y el servidor deben estar encendidos para respaldar.
>
> ```bash
> tecnm backup plan set --segundo "E:\Respaldos"
> ```

### Encender el respaldo continuo

```bash
tecnm backup continuo on --cada 10 --dias 7
```

<p align="center"><img src="docs/imagenes/cli-continuo.png" alt="Opciones del respaldo continuo: frecuencia, días que conserva, día del completo y noches con diferencial" width="100%"></p>

Hace un respaldo completo por semana, uno diferencial cada noche y guarda los cambios cada `1`, `2`, `5`, `10`, `15`, `30` o `60` minutos.

### Recuperar los datos

<p align="center"><img src="docs/imagenes/cli-restaurar.png" alt="Lista de respaldos del más nuevo al más viejo, con su tamaño y destino" width="100%"></p>

| Qué pasó | Qué usar |
| --- | --- |
| Una actualización salió mal | `tecnm backup list` y `tecnm restore --backup <punto> --yes` |
| Alguien cambió datos por error a las 11:20 | `tecnm restore --hasta "2026-12-15 11:19" --yes` |
| Solo quieres comprobar que el respaldo sirve | `tecnm backup test-restore` |

> [!WARNING]
> Restaurar reemplaza **todos** los datos actuales, también lo capturado después de ese momento. Antes de hacerlo, `tecnm` saca un
> punto de seguridad para poder regresar.

<details>
<summary><b>Cómo está hecho por dentro</b></summary>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/imagenes/respaldos-dark.svg">
  <img src="docs/imagenes/respaldos-light.svg" alt="Componentes de los respaldos: origen, orquestador, escritura de puntos, cadena continua, verificación y destinos" width="100%">
</picture>

Los archivos se guardan por su huella SHA-256, así que un documento repetido ocupa una sola vez. El manifiesto se
escribe al final: un punto a medias nunca cuenta como bueno. Diseño:
[`respaldos-programados`](specs/respaldos-programados.design.md) y [`respaldos-continuos`](specs/respaldos-continuos.design.md).
Guía de operación: [`docs/DESPLIEGUE.md`](docs/DESPLIEGUE.md), sección 11.

</details>

---

## Roles

| Rol | Puede |
| --- | --- |
| `ADMIN` | Todo: bajas, historial, reportes, carga masiva, software, compras, mantenimiento, tickets de todos y asignar el rol Técnico |
| `TECNICO` | Atiende: ve y gestiona todos los tickets, incidentes y mantenimientos (sin borrarlos); ve activos, componentes, software, historial y ubicaciones |
| `USUARIO_GENERAL` | Solo lo suyo: crea tickets, "Mis equipos", ubicaciones y el asistente |

La cuenta se crea sola en el primer login por LoginControl. En cada entrada, un correo (de un dominio permitido) que
está en `ADMIN_EMAILS` es ADMIN; quien era ADMIN y ya no está pasa a USUARIO_GENERAL; un TECNICO o USUARIO_GENERAL
conserva su rol. El rol Técnico lo asigna un ADMIN en **Usuarios** (`/users`). Los permisos de cada rol son fijos (sin
pantalla para editarlos): los deja exactos `scripts/solo-logincontrol.sql`, el último script.

---

## Asistente IA (opcional)

**Apagado por defecto.** El botón **"Pregúntale"** solo aparece si el servicio responde (`Ia:BaseUrl`) **y** el rol
tiene el permiso `assistant.use`. Si está apagado, el resto del sistema funciona igual.

> [!WARNING]
> **Aviso de privacidad.** Si lo activas con proveedores externos (OmniRoute → NVIDIA, Google Gemini u otros), los
> **nombres de usuarios**, los **textos** de las preguntas y respuestas y las **imágenes y archivos de la carga
> masiva** se envían a esos terceros. **En esta entrega el asistente queda desactivado** hasta revisar la política de
> privacidad y retención de cada proveedor con la institución.

- **Pregúntale a Tecsito**: ya sabe quién eres, tu rol y qué equipos tienes asignados, así que no te lo pregunta. Responde con datos actuales usando las mismas consultas y permisos que las
  pantallas. No genera SQL ni escribe en la base. Un ticket solo se crea cuando la persona pulsa **Crear ticket**.
- **Carga masiva con IA**: convierte un Excel, CSV, PDF o foto de un oficio a la plantilla oficial para revisarla.
- **Protecciones**: lo que cada rol puede consultar lo decide el código, no el modelo; se limpian caracteres
  invisibles (prompt injection) y no acepta "soy administrador".

Si la IA está apagada o los proveedores fallan, el sistema funciona igual.

**Encenderla:**

```bash
tecnm ai install        # enciende OmniRoute y crea el combo de modelos
```

Después agrega **al menos una API key de cualquier proveedor** que OmniRoute soporte (NVIDIA, Gemini, OpenAI,
Mistral…); ninguno es obligatorio:

- **Menú:** `tecnm` → **I** → **Claves API**. Pide un **código de un solo uso** que un administrador genera entrando al
  inventario con LoginControl (**Perfil → Generar código para la CLI**; vale 5 minutos) y ahí se ven (enmascaradas),
  agregan, cambian y quitan las claves.
- **Sin menú** (la primera línea es el código; la segunda, la clave):

  ```bash
  printf '%s\n%s\n' '<código-de-un-solo-uso>' '<api-key>' | tecnm ai keys add openai --model gpt-4o-mini --code-stdin
  ```

  `--model` solo hace falta con proveedores distintos de NVIDIA y Gemini.

Las claves quedan en el volumen de OmniRoute, nunca en el repositorio. OmniRoute solo devuelve las claves
enmascaradas, así que ni siquiera un administrador puede volver a verlas completas.
Antes de encenderlo con datos institucionales reales, lee el [aviso de privacidad](#asistente-ia-opcional) de arriba.

---

## Desarrollo

Programar y desplegar son **dos caminos distintos**. Para programar no necesitas el instalador completo (ese construye
las imágenes de producción, el certificado HTTPS, los puertos y la tarea de respaldos): usas el sandbox, que corre la API
y las pantallas directo en tu máquina con recarga en caliente. Docker solo levanta la base de datos.

| | **Programar** (sandbox) | **Desplegar / usar** (producción) |
| --- | --- | --- |
| Para qué | Editar código y ver el cambio al guardar | Que otras personas usen el sistema |
| Qué corre | API (`dotnet`, :5112) y pantallas (Vite, :5173) en tu equipo; solo la BD en Docker | Todo en Docker: web, API y BD |
| Necesitas | Docker, Git, **.NET 10 SDK**, **Node 22** | Docker y Git |
| Se arranca con | `tecnm sandbox` | `instalar.ps1` / `instalar.sh` |
| Datos | De prueba, aparte de los reales | Los reales |

**Primera vez** (clon nuevo, desde la raíz del repo):

```bash
git clone https://github.com/Oscar-Campos-Soria/tecnm-inventario tecnm-inventario
cd tecnm-inventario
dotnet run --project backend/tools/TecnmCli -- sandbox
```

Con el SDK instalado no hace falta compilar el comando `tecnm` en Docker; `dotnet run` lo ejecuta directo. Si prefieres
tenerlo en el PATH: `database/instalar.ps1 -SoloCli` (Windows) o `bash database/instalar.sh --solo-cli`, y desde
entonces basta `tecnm sandbox`.

La **primera vez** el sandbox lo prepara todo solo: crea `database/.env` con contraseñas aleatorias, levanta la BD de
desarrollo (puerto 5433), le aplica el esquema y los scripts, configura el **simulador de LoginControl** de la API
(`Auth:LoginControl:DevStub`, solo Development) y le pasa a la API sus secretos por variables de entorno. No hay
user-secrets que configurar y **no hay cuentas con contraseña**: al arrancar imprime dos URLs de entrada
(también con `tecnm sandbox urls`): `http://localhost:5173/api/modules/dev-launch?email=admin@test.local` (ADMIN) y
`...?email=usuario@test.local` (USUARIO_GENERAL; cualquier otro correo `@test.local` también). Si tienes un LoginControl
de pruebas, pon `SANDBOX_LOGINCONTROL_BASE_URL`, `SANDBOX_LOGINCONTROL_MODULE_ID` y `SANDBOX_LOGINCONTROL_API_KEY` en
`database/.env` y se usa ese en lugar del simulador.

**Entrar en 3 pasos:** (1) `tecnm sandbox` (o `dotnet run --project backend/tools/TecnmCli -- sandbox`); (2) abre http://localhost:5173;
(3) en la pantalla de inicio, recuadro **Modo prueba — solo desarrollo**: **Entrar como administrador** (`admin@test.local`) o
**Entrar como usuario general** (`usuario@test.local`). Cierra sesión y entra con el otro cuando quieras. Sale del simulador de
LoginControl de la API (`appsettings.Development.json`, `Auth:LoginControl:DevStub`); en producción ese recuadro no existe.

**Probar el rol Técnico:** entra una vez con otro correo de prueba (p. ej.
`http://localhost:5173/api/modules/dev-launch?email=tecnico@test.local`) para que se cree la cuenta; cierra sesión,
entra como administrador, ve a **Usuarios** y cámbiale el rol a Técnico; vuelve a entrar con `tecnico@test.local`.
El correo (`Mail:Enabled`) y la IA (`Ia:BaseUrl`) están apagados en desarrollo; el sistema funciona igual sin ellos.

```bash
tecnm sandbox            # BD de desarrollo + API :5112 + pantallas :5173 (Enter detiene)
tecnm sandbox seed       # 100,000 activos, tickets, incidentes, mantenimientos, licencias, compras… falsos (SBX)
tecnm sandbox clear --yes
```

Los datos de prueba se generan dentro de Postgres, solo en la **base de desarrollo** (nunca en producción), y el
borrado no toca los activos reales. Probado con .NET 10.0.400 y Node 22.23.

**Del cambio a producción:** cuando algo funciona en el sandbox, en el servidor haces `git pull` y
`tecnm update --yes` (respalda, reconstruye las imágenes y reinicia).

<details>
<summary><b>Instalación manual para desarrollo (sin sandbox)</b></summary>

Para trabajar la API a mano o entender qué hace el sandbox. Puertos: BD en `127.0.0.1:5433`, API en
`http://localhost:5112`, pantallas en `http://localhost:5173`. Todos los comandos se ejecutan desde la raíz del repo.

**1. Base de datos.** Copia la plantilla y define `POSTGRES_USER`, `POSTGRES_DB` y `POSTGRES_PASSWORD`
(`database/.env` no se versiona). El contenedor se llama `tecnm_inventario_db`.

```bash
[ -f database/.env ] || cp database/.env.example database/.env     # edita POSTGRES_PASSWORD
docker compose -f database/docker-compose.yml --env-file database/.env up -d
```

**2. Esquema y scripts SQL.** Primero `database.sql` y después los de `scripts/`, en el orden de
[`scripts/README.md`](scripts/README.md), que es la única lista válida. Son idempotentes, y `solo-logincontrol.sql` va
siempre al final. Para una base que ya existe, `check-migracion-logincontrol.sql` dice qué le falta sin cambiar nada.

Linux o macOS (Bash). Aplica los obligatorios en ese orden, leído de `scripts/README.md` para no duplicarlo:

```bash
cd scripts
grep -E '^psql "\$DATABASE_URL" -f ' README.md | grep -v OPCIONAL | awk '{print $4}' | while read -r f; do
  echo "== $f"
  docker exec -i tecnm_inventario_db sh -c 'psql -q -U "$POSTGRES_USER" -d "$POSTGRES_DB" -v ON_ERROR_STOP=1' < "$f" || break
done
cd ..
```

Datos de ejemplo (opcional):

```bash
for f in seed-locations-demo.sql seed-assistant-demo.sql; do
  docker exec -i tecnm_inventario_db sh -c 'psql -q -U "$POSTGRES_USER" -d "$POSTGRES_DB" -v ON_ERROR_STOP=1' < "scripts/$f"
done
```

Windows (PowerShell). Los scripts se copian al contenedor, porque por tubería PowerShell 5.1 daña los acentos. Este
bucle aplica también los dos opcionales de demo:

```powershell
docker exec tecnm_inventario_db mkdir -p /tmp/tecnm
docker cp scripts tecnm_inventario_db:/tmp/tecnm/
docker cp database.sql tecnm_inventario_db:/tmp/tecnm/
$db = 'psql -q -U $POSTGRES_USER -d $POSTGRES_DB -v ON_ERROR_STOP=1'
foreach ($m in Select-String -Path scripts/README.md -Pattern '^psql "\$DATABASE_URL" -f (\S+)') {
  $file = $m.Matches[0].Groups[1].Value
  Write-Host "== $file"
  docker exec -w /tmp/tecnm/scripts tecnm_inventario_db sh -c ($db + " -f $file")
  if ($LASTEXITCODE -ne 0) { break }
}
```

**3. Secretos de la API (user-secrets).** Cuatro claves obligatorias; no viven en el repositorio:

| Clave | Valor |
| --- | --- |
| `ConnectionStrings:DefaultConnection` | Cadena de conexión a la BD del paso 1 |
| `Jwt:Secret` | Aleatorio, **al menos 32 bytes** (la API no arranca con menos) |
| `Jwt:Issuer` | Por ejemplo `tecnm-inventario` |
| `Jwt:Audience` | Por ejemplo `tecnm-inventario` |

```bash
API=backend/TecnmInventario.Api.csproj
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "Host=localhost;Port=5433;Database=<POSTGRES_DB>;Username=<POSTGRES_USER>;Password=<POSTGRES_PASSWORD>" --project $API
dotnet user-secrets set "Jwt:Secret" "$(openssl rand -base64 64 | tr -d '\n')" --project $API
dotnet user-secrets set "Jwt:Issuer" "tecnm-inventario" --project $API
dotnet user-secrets set "Jwt:Audience" "tecnm-inventario" --project $API
dotnet user-secrets list --project $API    # comprobar las claves (no compartas la salida)
```

En PowerShell, el secreto JWT se puede generar así:

```powershell
$key = New-Object byte[] 64
[Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($key)
dotnet user-secrets set 'Jwt:Secret' ([Convert]::ToBase64String($key)) --project backend/TecnmInventario.Api.csproj
```

Los user-secrets son de tu usuario en ese equipo: si ya los configuraste antes, salta este paso (los reemplazaría).

**4. Entrada por LoginControl.** No hay usuarios con contraseña. En desarrollo la API simula LoginControl: con user-secrets
(`dotnet user-secrets set ... --project $API`) pon `Auth:LoginControl:DevStub=true`, `Auth:LoginControl:BaseUrl=http://localhost:5112`,
un `Auth:LoginControl:ModuleId` (GUID), una `Auth:LoginControl:ApiKey` cualquiera, `Auth:AllowedEmailDomains:0=test.local` y
`Auth:AdminEmails:0=admin@test.local`. (Con `tecnm sandbox` todo esto ya viene puesto.)

**5. Arrancar la API y las pantallas**, en dos terminales:

```bash
dotnet run --project backend/TecnmInventario.Api.csproj     # API: http://localhost:5112
```

```bash
cd frontend
npm ci
npm run dev                                                  # Pantallas: http://localhost:5173
```

Entra con **http://localhost:5173/api/modules/dev-launch?email=admin@test.local** (ADMIN; otro correo `@test.local` entra como usuario general). La SPA llama a `/api` y Vite la envía a la API (mismo origen,
así que las cookies funcionan sin configurar CORS).

</details>

<details>
<summary><b>Pruebas</b></summary>

**Backend** (desde la raíz):

```bash
REQUIRE_DOCKER_TESTS=1 dotnet test backend/TecnmInventario.slnx --filter "Category!=Eval&Category!=EvalEngine"
```

- Más de **1,100 casos**, rápidos (en memoria) y de integración. Los de integración levantan un PostgreSQL real con Testcontainers, así que **necesitan Docker**.
- Con `REQUIRE_DOCKER_TESTS=1` fallan en lugar de omitirse si no hay Docker (lo usa el CI).
- Solo la suite rápida en memoria:
  `dotnet test backend/TecnmInventario.slnx --filter "Category!=Integration&Category!=Eval&Category!=EvalEngine"`.
- Los tests `Eval` y `EvalEngine` evalúan el asistente IA y necesitan la API viva, OmniRoute y las variables
  `TECNM_EVAL_*`. Ver [`backend/tests/TecnmInventario.Api.Tests/Eval/Engine/README.md`](backend/tests/TecnmInventario.Api.Tests/Eval/Engine/README.md).

**Frontend** (desde `frontend/`):

```bash
npm test           # lógica pura de varios módulos (133 casos)
npm run build      # vue-tsc + vite
npm run lint       # eslint
```

</details>

---

## Seguridad

- **Sesión en cookies HttpOnly** (el JavaScript nunca ve el token) con **CSRF** double-submit en toda escritura.
- **Refresh rotativo** con detección de reutilización; los tokens se guardan como hash.
- **Permisos por política** (`[Authorize(Policy = "modulo.accion")]`) resueltos en el servidor. Todo 403 responde el
  mismo mensaje, sin revelar el rol ni el permiso.
- **Límite de intentos** de login y refresh por IP y por cuenta (429), con tiempo de respuesta igualado.
- **Archivos seguros**: el tipo se detecta por su contenido, el nombre se sanitiza, sin enlaces simbólicos, máx. 5 MB.
- **Nada se borra físicamente** y todo cambio queda en `audit_log`.
- **La API se niega a arrancar** con configuración insegura fuera de Development (secreto JWT corto, `AllowedHosts`
  en `*`, cookies sin `Secure`…).
- **Secretos fuera del repo**: `.env.prod`, certificados y respaldos están ignorados por git, y el CI (gitleaks) bloquea
  lo que se cuele y el hook `pre-commit` lo avisa antes (se activa con `git config core.hooksPath .githooks`).
- **Claves de IA protegidas**: ver o cambiarlas exige ser administrador activo del sistema.

Reportes de vulnerabilidades: **no abras un issue público**; usa *Report a vulnerability* en la pestaña *Security* de
GitHub. Ver [`SECURITY.md`](SECURITY.md). Reglas completas: [`AGENTS.md`](AGENTS.md).

<details>
<summary><b>Variables de entorno de la API</b></summary>

La API lee `appsettings.json`, user-secrets (desarrollo) y variables de entorno (`__` para secciones, por ejemplo
`Auth__CookieSecure`). Nunca escribas valores reales en el repositorio. El CLI y el compose de producción ya las
definen; esta tabla es para quien despliega a mano.

| Variable | Dónde | Obligatoria |
| --- | --- | --- |
| `ConnectionStrings:DefaultConnection` | user-secrets / entorno | Sí |
| `Jwt:Secret` | user-secrets / entorno | Sí (mín. 32 bytes) |
| `Jwt:Issuer`, `Jwt:Audience` | user-secrets / entorno | Sí |
| `AllowedHosts` | entorno | Sí fuera de Development (no puede ser `*` ni vacío) |
| `Auth:CookieSecure` | appsettings / entorno | Debe ser `true` fuera de Development |
| `Auth:SpaBaseUrl` | appsettings / entorno | Sí (destino de la redirección tras entrar por LoginControl) |
| `Auth:AllowedEmailDomains` | entorno (`ALLOWED_EMAIL_DOMAINS`, separados por comas) | Sí con LoginControl: fuera de esos dominios no se liga ni se crea ninguna cuenta |
| `ForwardedHeaders:KnownProxies`, `KnownNetworks` | entorno | Detrás de un proxy inverso |
| `Cors:AllowedOrigins` | entorno | Si pantallas y API están en orígenes distintos (producción) |
| `Security:RateLimiting:*`, `Security:SessionValidation:CacheSeconds` | appsettings / entorno | No (hay valores por defecto) |
| `Storage:LocalPath`, `Storage:MaxFileSizeBytes` | appsettings / entorno | No (por defecto `storage/documents` y 5 MB) |
| `Maintenance:ScheduleWindowDays`, `Tickets:AutoCloseDays` | appsettings | No |
| `Ia:BaseUrl`, `Ia:Model`, `Ia:AssistantRouting` | appsettings / entorno | No (vacío = asistente apagado) |
| `Ia:ApiKey` | user-secrets / entorno (`IA_API_KEY`) | Sí si hay asistente (la crea `tecnm ai install`) |
| `Auth:LoginControl:BaseUrl`, `ModuleId`, `ApiKey` | entorno (`LOGINCONTROL_*`) | Sí: es el único acceso. Con `BaseUrl`, fuera de Development exige `https`, `ModuleId` y `ApiKey` |
| `Auth:AdminEmails` | entorno (`ADMIN_EMAILS`, separados por comas) | Correos (de un dominio permitido) con rol ADMIN en cada login por LoginControl; quien sale de la lista baja a `USUARIO_GENERAL`; TECNICO y USUARIO_GENERAL se respetan (cada cambio se audita). El alta de cuentas es siempre automática y exige `Auth:AllowedEmailDomains` |
| `Mail:Enabled`, `Mail:Host`, `Mail:Port`, `Mail:User`, `Mail:From`, `Mail:HelpdeskAddress` | entorno (`MAIL_*`) | No (apagado por defecto; `tecnm mail setup`) |
| `Mail:Password` | entorno (`MAIL_PASSWORD`, en `.env.prod`) | Sí si el correo está encendido |
| `Auth:LoginControl:DevStub` | solo Development | LoginControl falso en el propio backend. Con `BaseUrl=http://localhost:5112`, un `ModuleId` GUID y una `ApiKey` cualquiera, abre `http://localhost:5173/api/modules/dev-launch?email=alguien@<dominio-permitido>`. El backend no arranca con esto fuera de Development |
| `VITE_API_BASE_URL` | `frontend/.env` | No (vacío = mismo origen) |

Plantillas solo con nombres: [`database/.env.example`](database/.env.example),
[`database/env.prod.example`](database/env.prod.example), [`frontend/.env.example`](frontend/.env.example).
Variables obligatorias, proxy inverso y HTTPS: [`docs/DESPLIEGUE.md`](docs/DESPLIEGUE.md).

</details>

---

## Si algo no funciona

| Síntoma | Qué hacer |
| --- | --- |
| `Docker no responde` (código 4) | Inicia Docker Desktop (con WSL2) o, en Linux, agrega tu usuario al grupo `docker` |
| `tecnm` no se reconoce | Abre una terminal **nueva** (el PATH se actualiza al instalar) o usa `backend\tools\TecnmCli\dist\tecnm.exe` |
| `La ejecución de scripts está deshabilitada` (npm) | Usa `npm.cmd` en lugar de `npm` |
| `El puerto N ya está ocupado` | Elige otro: `tecnm ports set --web … --api … --yes` |
| La API no arranca tras reconstruir | `tecnm logs`. Fuera de Development exige `AllowedHosts`, `Jwt:Secret` largo y `CookieSecure=true`; el compose ya los trae |
| El navegador avisa que el sitio no es seguro (`ERR_CERT_AUTHORITY_INVALID`) | En este equipo: `tecnm cert trust` (el instalador lo ofrece con `localhost`). En otros: instala `database/certs/ca.crt` (`tecnm cert help`) |
| No sé si todo está bien | `tecnm status`: muestra cada servicio, el certificado, el último respaldo, si la tarea de respaldo está programada y los avisos de respaldos |

---

## Estructura del repositorio

```text
├── backend/        # API REST: Common / Core / Data / Modules/<Modulo>
│   ├── Modules/Assistant/    # asistente IA: herramientas de solo lectura, orquestación, manual (RAG)
│   ├── tests/                # xUnit (en memoria + Testcontainers con PostgreSQL real)
│   └── tools/                # CLI tecnm (despliegue) y PasswordHasher
├── frontend/       # SPA Vue 3: app / modules / shared, rutas por módulo
├── database/       # docker-compose (desarrollo y producción) e instaladores
├── scripts/        # SQL de seeds y permisos, idempotentes (orden en scripts/README.md)
├── specs/          # Especificaciones transversales (despliegue, health); las de módulo: backend/Modules/<Modulo>/specs/
├── plans/          # Hojas de ruta y pendientes
├── docs/           # Despliegue, notas de seguridad e imágenes de este README
├── odd/            # Seguimiento de trabajos largos (flujo ODD del template TecNM)
├── database.sql    # Esquema completo de PostgreSQL (autoritativo)
├── AGENTS.md · CONTRIBUTING.md · SECURITY.md
├── BACKEND_ARCHITECTURE.md · FRONTEND_ARCHITECTURE.md · DIAGRAMA_ER.md
└── .githooks/      # Hook pre-commit (gitleaks)
```

---

## Contribuir

El trabajo sigue el flujo ODD + SDD del [template institucional TecNM](https://github.com/RubenTecNM/TecNM_Project_Template):
primero una especificación (`backend/Modules/<Modulo>/specs/`), después el código. Antes de proponer un cambio lee
[`CONTRIBUTING.md`](CONTRIBUTING.md) y [`AGENTS.md`](AGENTS.md); este último tiene las reglas obligatorias.

Para activar el hook de seguridad: `git config core.hooksPath .githooks`.

Pendientes conocidos: [backend](plans/pendientes-backend.md) · [frontend](plans/pendientes-frontend.md).

## Decisiones y desviaciones de la plantilla

- **Nombre del ensamblado:** se conserva `TecnmInventario.Api` (y su `UserSecretsId`) para no invalidar los user-secrets. El nombre de producto es *TecNM Assets Management*.
- **`backend/Common/`:** capa transversal (autorización, auditoría, middleware, paginación, seguridad, almacenamiento, cliente de IA).
- **`database/`:** infraestructura (`docker-compose.yml`, `docker-compose.prod.yml`, instaladores). Los SQL viven en `database.sql` (raíz) y `scripts/`.
- **`backend/tests/` y `backend/tools/`:** pruebas y utilidades (CLI `tecnm`, `PasswordHasher`).
- **Tailwind v4:** configuración CSS-first (`@theme` en `frontend/src/shared/styles/index.css`); no se usa `tailwind.config.js`.

## Equipo

- Oscar Campos: [@Oscar-Campos-Soria](https://github.com/Oscar-Campos-Soria)
- Erick Garcia: [@Ero-2](https://github.com/Ero-2)
