job "pg" {
  namespace = "mesh"
  type = "service"
  datacenters = ["dc1"]
  meta = {
    "deployify-managed" = "true"
  }
  group "pg" {
    count = 1
    update {
      min_healthy_time = "30s"
      healthy_deadline = "10m"
      progress_deadline = "15m"
      auto_revert = true
    }
    network {
      mode = "bridge"
    }
    service {
      name = "pg"
      port = "5432"
      connect {
        sidecar_service {
        }
      }
    }
    task "pg" {
      driver = "podman"
      config {
        image = "docker.io/library/postgres:17"
      }
      template {
        data = "{{ with nomadVar \"nomad/jobs/pg\" -}}\nPOSTGRES_PASSWORD={{ (index . \"@@deployify-secrets-rev@@__POSTGRES_PASSWORD\").Value | toJSON }}\n{{- end }}\n"
        destination = "secrets/deployify.env"
        env = true
        change_mode = "restart"
      }
      resources {
        cpu = 256
        memory = 256
      }
    }
  }
}
