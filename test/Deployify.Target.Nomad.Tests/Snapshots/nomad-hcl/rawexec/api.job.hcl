job "api" {
  namespace = "default"
  type = "service"
  datacenters = ["dc1"]
  meta = {
    "deployify-managed" = "true"
  }
  group "api" {
    count = 3
    update {
      min_healthy_time = "30s"
      healthy_deadline = "10m"
      progress_deadline = "15m"
      auto_revert = true
    }
    network {
      mode = "host"
      port "http" {
        static = 8080
      }
      port "https" {
        static = 8443
      }
    }
    service {
      name = "api"
      port = "http"
      provider = "nomad"
      check {
        type = "tcp"
        interval = "10s"
        timeout = "2s"
        check_restart {
          limit = 3
          grace = "10m"
        }
      }
    }
    task "api" {
      driver = "raw_exec"
      artifact {
        source = "https://artifacts.example.com/api.zip"
        options {
          archive = "zip"
        }
        destination = "local/"
      }
      config {
        command = "/bin/sh"
        args = ["local/deployify-start.sh"]
      }
      env = {
        "PLAIN" = "hello \"quoted\" %%{x} $${y}"
        "Odd.Key-Name" = "x"
      }
      template {
        data = "{{ $svc0 := \"\" }}{{ range nomadService 1 (env \"NOMAD_ALLOC_ID\") \"pg\" }}{{ $svc0 = .Address }}{{ end }}{{ if eq $svc0 \"\" }}{{ with nomadVar \"nomad/jobs/api/api/api\" }}{{ end }}{{ end -}}\n{{ with nomadVar \"nomad/jobs/api\" -}}\nConnectionStrings__db={{ (index . \"@@deployify-secrets-rev@@__ConnectionStrings__db\").Value | replaceAll \"@@deployify-svc:pg@@\" $svc0 | toJSON }}\n{{- end }}\n"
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
