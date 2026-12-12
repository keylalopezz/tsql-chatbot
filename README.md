# Chat TSQL: habla con tu base de datos en español

Chatbot que **consulta y modifica una base de datos PostgreSQL usando lenguaje natural**. Escribes una pregunta como *«¿qué empleado vendió más en 2007?»*, el modelo **Google Gemini** la traduce a SQL, la app **valida** ese SQL, lo ejecuta en **PostgreSQL 18 (Neon)** y te responde en español con los datos. Los cambios (agregar, modificar o borrar) muestran una **vista previa** y no se aplican hasta que los confirmas.

- **App en vivo:** https://tsql-chatbot.onrender.com
- **Video (3:43):** https://youtu.be/exSZj5WX7Hs
- **Artículos en dev.to:** [De una pregunta en español a SQL seguro](https://dev.to/keylalopezz/de-una-pregunta-en-espanol-a-sql-seguro-construi-un-chatbot-que-consulta-y-modifica-postgresql-con-1g4l) (Keyla) · [Del commit a producción sin tocar la consola](https://dev.to/adriansalasepis/del-commit-a-produccion-sin-tocar-la-consola-desplegue-un-chatbot-sql-con-terraform-neon-render-goh) (Adrian)
- **Datos:** la base de ejemplo **TSQL** del curso Base de Datos II (clientes, productos, órdenes, empleados), migrada de SQL Server a PostgreSQL.
- **Despliegue 100 % automatizado:** Terraform crea la base en Neon y el servicio en Render; GitHub Actions prueba, despliega y verifica cada cambio.

> Actividad Grupal 01 – Unidad III, Base de Datos II (UPT). Equipo: Keyla Noelia Lopez Ojeda y Adrian Fabricio Salas Acuña.

[![Video: Chat TSQL en menos de 4 minutos](https://img.youtube.com/vi/exSZj5WX7Hs/maxresdefault.jpg)](https://youtu.be/exSZj5WX7Hs)

![Chat TSQL respondiendo una consulta](docs/img/app-consulta.png)

## Cómo funciona

```mermaid
flowchart LR
    U[Usuario] -->|pregunta en español| A[App .NET 10<br/>Render]
    A -->|esquema real + pregunta| G[Gemini]
    G -->|JSON: tipo, SQL, explicación| A
    A --> V{SqlGuard<br/>validador}
    V -->|rechazado| U
    V -->|SELECT| R[(PostgreSQL 18<br/>Neon)]
    V -->|INSERT/UPDATE/DELETE| P[Vista previa<br/>transacción revertida]
    P -->|¿confirmas?| U
    U -->|sí| R
    R -->|filas| A
    A -->|resumen en español + tabla| U
```

1. **El esquema real se describe al modelo.** Al arrancar, la app lee de `pg_catalog` las tablas, columnas, claves y comentarios, y algunos valores reales (los países y categorías están en inglés), y arma con eso el prompt. Así el modelo nunca inventa columnas.
2. **Gemini responde con JSON estructurado** (`kind`, `sql`, `explanation`) gracias a `responseSchema`, con temperatura 0,1 y razonamiento bajo para que sea rápido.
3. **El SQL se valida antes de tocar la base** (ver [Seguridad](#seguridad-cinco-barreras)).
4. **Lecturas:** se ejecutan en una transacción `READ ONLY` con límite de 5 s y 200 filas; luego Gemini resume el resultado en una a tres frases.
5. **Escrituras:** se ejecutan primero en una transacción que se revierte (vista previa con las filas que cambiarían) y se guarda un token de un solo uso por 5 minutos. Solo con **Aplicar cambio** se ejecutan de verdad.
6. **Autocorrección:** si PostgreSQL devuelve un error de sintaxis o de columna, el error se le devuelve al modelo una vez para que corrija su SQL.
7. **Preguntas de seguimiento:** el navegador envía las últimas 4 preguntas con su SQL, así funciona *«¿y solo los de Alemania?»*.

## Seguridad: cinco barreras

| # | Barrera | Qué detiene |
|---|---|---|
| 1 | **Prompt con reglas** | Pide una sola sentencia, sin DDL, con `WHERE` en `UPDATE`/`DELETE` y `LIMIT` en listados. |
| 2 | **`SqlGuard`** (C#) | Solo una sentencia `SELECT`/`WITH`/`INSERT`/`UPDATE`/`DELETE`; rechaza `;`, comentarios, `$$`, `DROP`, `ALTER`, `TRUNCATE`, `GRANT`, `COPY`, `SELECT INTO`, `FOR UPDATE`, funciones `pg_*`, `information_schema` y `UPDATE`/`DELETE` sin `WHERE`. Ignora las palabras que están dentro de cadenas de texto. |
| 3 | **Transacciones** | Lecturas en `READ ONLY`; escrituras con vista previa revertida, confirmación y máximo 25 filas afectadas. `statement_timeout` de 5 s. |
| 4 | **Rol `chatbot_app`** | Usuario de PostgreSQL con permisos mínimos: lee todo, escribe solo en `production` y `sales`, `hr.employees` es de solo lectura y no puede crear ni borrar tablas. |
| 5 | **Límites de uso** | 8 preguntas por minuto por visitante (cuida la cuota gratuita de Gemini) y reinicio diario de los datos de la demo. |

## Ejemplos

| Pregunta | SQL generado (resumido) |
|---|---|
| ¿Cuáles son los 5 productos que más dinero generaron? | `SELECT p.productname, round(sum(od.unitprice*od.qty*(1-od.discount)),2) ... GROUP BY ... ORDER BY ... DESC LIMIT 5` |
| ¿Cuántos clientes hay por país? | `SELECT country AS pais, count(custid) ... GROUP BY country ORDER BY ... DESC` |
| ¿Qué empleado vendió más en 2007? | `... FROM hr.employees e JOIN sales.ordervalues v ... WHERE extract(year FROM v.orderdate) = 2007 ...` |
| Agrega un transportista llamado Rapido Tacna | `INSERT INTO sales.shippers (companyname, phone) VALUES (...) RETURNING *` → **pide confirmación** |
| Cambia la ciudad del empleado 1 a Tacna | `UPDATE hr.employees ...` → **rechazado por PostgreSQL**: el rol no tiene permiso |
| ¿Cuál es la capital de Francia? | No genera SQL: responde que solo atiende preguntas sobre la base |

## Capturas

| Pregunta de seguimiento (funciones de ventana) | Vista previa de un cambio |
|---|---|
| ![Seguimiento](docs/img/app-seguimiento.png) | ![Confirmación](docs/img/app-confirmacion.png) |
| **El rol de la app no puede tocar `hr.employees`** | **En el celular** |
| ![Permiso denegado](docs/img/app-permiso.png) | <img src="docs/img/app-movil.png" alt="Vista móvil" width="260"> |

| Pipeline: pruebas → despliegue → verificación | Estado de Terraform cifrado como artefacto |
|---|---|
| ![ci-cd](docs/img/gh-cicd.png) | ![infra](docs/img/gh-infra-resumen.png) |

## Arquitectura y nube

| Pieza | Servicio | Detalle |
|---|---|---|
| Base de datos | **Neon** (PostgreSQL 18 serverless, `aws-us-east-2`) | Plan gratuito, proyecto creado por Terraform. |
| App | **Render** Web Service gratuito (Ohio) | Construye el `Dockerfile` de este repo; health check en `/health`. |
| IA | **Google Gemini** (`gemini-flash-lite-latest`, con respaldo en otros modelos) | API key gratuita de Google AI Studio. |
| Infraestructura | **Terraform** (`kislerdm/neon`, `render-oss/render`) | Estado cifrado con AES-256 como artefacto de GitHub Actions. |
| CI/CD | **GitHub Actions** | Pruebas contra PostgreSQL 18 real, despliegue y verificación en producción. |

### Workflows

| Workflow | Cuándo | Qué hace |
|---|---|---|
| [`ci-cd.yml`](.github/workflows/ci-cd.yml) | Push a `main`, PR o manual | Carga la base TSQL en un PostgreSQL 18 de servicio, ejecuta las pruebas con el rol `chatbot_app`, construye la imagen Docker, despliega ese commit en Render, espera a que esté `live`, verifica la versión y hace una pregunta real a la app publicada. |
| [`infra.yml`](.github/workflows/infra.yml) | Cambios en `infra/` o manual | `terraform apply` (Neon + Render), migra la base con `psql` (esquema, datos, vistas, rol de la app) y despliega. |
| [`reset-demo.yml`](.github/workflows/reset-demo.yml) | Todos los días a las 05:00 (Perú) | Vuelve a cargar los datos originales para que la demo pública empiece limpia. |

Secretos del repositorio: `NEON_API_KEY`, `NEON_ORG_ID`, `RENDER_API_KEY`, `RENDER_OWNER_ID`, `GEMINI_API_KEY`, `APP_DB_PASSWORD` y `TF_STATE_PASSPHRASE`.

## Estructura

```
db/                 Esquema, datos y vistas de TSQL para PostgreSQL + rol chatbot_app
infra/main.tf       Neon + Render con Terraform
src/TsqlChatbot/    App ASP.NET Core 10 (API + interfaz web en wwwroot)
  Services/
    SqlGuard.cs       Validador de SQL
    SchemaCatalog.cs  Lee el esquema real para el prompt
    GeminiClient.cs   Cliente REST de Gemini con respaldo entre modelos
    QueryRunner.cs    Lecturas READ ONLY y escrituras con vista previa
    ChatService.cs    Flujo pregunta → SQL → validación → ejecución → respuesta
tests/              49 pruebas (xUnit v3): validador, flujo del chat y base real
```

## Ejecutarlo localmente

```bash
# 1. PostgreSQL con la base TSQL
docker run -d --name pg -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=tsql -p 5432:5432 postgres:18
psql postgres://postgres:postgres@localhost/tsql -f db/001_schema.sql -f db/002_data.sql \
     -f db/003_views.sql -v app_password=apppass -f db/004_app_role.sql

# 2. La app (necesita una API key gratuita de https://aistudio.google.com/apikey)
export DATABASE_URL="postgres://chatbot_app:apppass@localhost:5432/tsql?sslmode=disable"
export GEMINI_API_KEY="tu-api-key"
dotnet run --project src/TsqlChatbot
```

Pruebas: `TEST_DATABASE_URL=$DATABASE_URL dotnet test --solution TsqlChatbot.sln`.

## Datos

La base TSQL es la base de ejemplo del libro *T-SQL Fundamentals* (Itzik Ben-Gan) que usamos en los laboratorios del curso. Los datos se exportaron del respaldo `TSQL.bak` restaurado en SQL Server 2025 y se convirtieron a PostgreSQL (`nvarchar` → `varchar`, `money` → `numeric(19,4)`, `bit` → `boolean`, `IDENTITY` → `GENERATED BY DEFAULT AS IDENTITY`). Los nombres de clientes y productos vienen anonimizados (`Customer NRZBB`, `Product HHYDP`).
