# Infraestructura del chatbot como código:
#   - Neon: proyecto PostgreSQL 18 con la base tsql y su rol dueño.
#   - Render: Web Service gratuito que construye el Dockerfile de este repositorio.
# El esquema, los datos y el rol de la app (chatbot_app) los aplica el workflow
# infra.yml con psql, usando la conexión que este archivo entrega como salida.

terraform {
  required_version = ">= 1.6"

  required_providers {
    neon = {
      source  = "kislerdm/neon"
      version = "~> 0.18"
    }
    render = {
      source  = "render-oss/render"
      version = "~> 1.9"
    }
  }
}

provider "neon" {}

provider "render" {
  wait_for_deploy_completion = false
}

variable "neon_org_id" {
  description = "Organización de Neon donde se crea el proyecto"
  type        = string
}

variable "app_db_password" {
  description = "Contraseña del rol chatbot_app (lo crea db/004_app_role.sql)"
  type        = string
  sensitive   = true
}

variable "gemini_api_key" {
  description = "API key de Google Gemini"
  type        = string
  sensitive   = true
}

variable "repo_url" {
  description = "Repositorio público que Render construye"
  type        = string
}

# ---------------------------------------------------------------------------
# Neon (PostgreSQL serverless)
# ---------------------------------------------------------------------------
resource "neon_project" "chatbot" {
  name       = "tsql-chatbot"
  org_id     = var.neon_org_id
  region_id  = "aws-us-east-2"
  pg_version = 18

  # El plan gratuito permite hasta 6 horas de historial para restaurar a un punto en el tiempo.
  history_retention_seconds = 21600

  branch {
    name          = "main"
    database_name = "tsql"
    role_name     = "tsql_owner"
  }
}

locals {
  # La app usa el rol con permisos mínimos y la conexión directa (sin pooler).
  app_database_url = "postgresql://chatbot_app:${urlencode(var.app_db_password)}@${neon_project.chatbot.database_host}/tsql?sslmode=require"
}

# ---------------------------------------------------------------------------
# Render (Web Service gratuito, construido desde el Dockerfile)
# ---------------------------------------------------------------------------
resource "render_web_service" "app" {
  name              = "tsql-chatbot"
  plan              = "free"
  region            = "ohio"
  health_check_path = "/health"

  runtime_source = {
    docker = {
      repo_url            = var.repo_url
      branch              = "main"
      dockerfile_path     = "./Dockerfile"
      context             = "."
      # Los despliegues los dispara el pipeline cuando las pruebas pasan.
      auto_deploy_trigger = "off"
    }
  }

  env_vars = {
    "PORT"            = { value = "8080" }
    "DATABASE_URL"    = { value = local.app_database_url }
    "GEMINI_API_KEY"  = { value = var.gemini_api_key }
    "GEMINI_MODEL"    = { value = "gemini-flash-lite-latest,gemini-3.1-flash-lite,gemini-flash-latest" }
    "GEMINI_THINKING" = { value = "low" }
  }
}

# ---------------------------------------------------------------------------
# Salidas
# ---------------------------------------------------------------------------
output "app_url" {
  value = render_web_service.app.url
}

output "render_service_id" {
  value = render_web_service.app.id
}

output "neon_project_id" {
  value = neon_project.chatbot.id
}

output "database_host" {
  value = neon_project.chatbot.database_host
}

output "owner_connection_uri" {
  value     = neon_project.chatbot.connection_uri
  sensitive = true
}
