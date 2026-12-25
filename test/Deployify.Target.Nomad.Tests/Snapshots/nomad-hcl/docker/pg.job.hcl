job "pg" {
  namespace = "apps"
  type = "service"
  datacenters = ["dc1", "dc2"]
  meta = {
    "deployify-managed" = "true"
  }
  group "pg" {
    count = 1
    update {
      min_healthy_time = "30s"
      healthy_deadline = "10m"
      progress_deadline = "15m"
      auto_revert = false
    }
    network {
      mode = "host"
      port "tcp" {
        to = 5432
      }
    }
    service {
      name = "pg"
      port = "tcp"
      provider = "consul"
      tags = ["deployify-port-tcp=$${NOMAD_HOST_PORT_tcp}"]
      check {
        type = "tcp"
        interval = "15s"
        timeout = "1500ms"
        check_restart {
          limit = 3
          grace = "10m"
        }
      }
    }
    task "pg" {
      driver = "docker"
      config {
        image = "docker.io/library/postgres:17"
        ports = ["tcp"]
      }
      template {
        data = "{{ with nomadVar \"nomad/jobs/pg\" -}}\nPOSTGRES_PASSWORD={{ (index . \"@@deployify-secrets-rev@@__POSTGRES_PASSWORD\").Value | toJSON }}\n{{- end }}\n"
        destination = "secrets/deployify.env"
        env = true
        change_mode = "restart"
      }
      resources {
        cpu = 300
        memory = 512
      }
    }
  }
}
