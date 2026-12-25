job "api" {
  namespace = "mesh"
  type = "service"
  datacenters = ["dc1"]
  meta = {
    "deployify-managed" = "true"
  }
  group "api" {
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
      name = "api"
      port = "8080"
      check {
        type = "tcp"
        port = "8080"
        address_mode = "alloc"
        interval = "10s"
        timeout = "2s"
        check_restart {
          limit = 3
          grace = "10m"
        }
      }
      connect {
        sidecar_service {
          proxy {
            upstreams {
              destination_name = "pg"
              local_bind_port = 15000
            }
          }
        }
      }
    }
    service {
      name = "api-metrics"
      port = "9090"
      connect {
        sidecar_service {
        }
      }
    }
    task "api" {
      driver = "docker"
      config {
        image = "reg.example.com/app/api:v1.0.0"
        auth {
          username = "ci"
          password = "$${secret.registry.password}"
          server_address = "https://reg.example.com"
        }
      }
      env = {
        "NOMAD_UPSTREAM_ADDR_PG" = "localhost:15000"
        "PLAIN" = "hello \"quoted\" $${y}"
        "DAPR_HTTP_PORT" = "3500"
        "DAPR_GRPC_PORT" = "50001"
      }
      template {
        data = "{{ with nomadVar \"nomad/jobs/api\" -}}\nConnectionStrings__db={{ (index . \"@@deployify-secrets-rev@@__ConnectionStrings__db\").Value | toJSON }}\n{{- end }}\n"
        destination = "secrets/deployify.env"
        env = true
        change_mode = "restart"
      }
      secret "registry" {
        provider = "nomad"
        path = "nomad/jobs/api/api"
      }
      resources {
        cpu = 256
        memory = 256
      }
    }
    task "api-dapr" {
      driver = "docker"
      config {
        image = "daprio/daprd:latest"
        args = ["./daprd", "--app-id", "api", "--dapr-http-port", "3500", "--dapr-grpc-port", "50001", "--metrics-port", "9091", "--log-level", "info", "--app-port", "8080", "--resources-path", "/local/dapr/components"]
      }
      template {
        data = "apiVersion: dapr.io/v1alpha1\nkind: Component\nmetadata:\n  name: statestore\nspec:\n  type: state.redis\n  version: v1\n  metadata:\n    # Shipped as it is: \"{{ .NotATemplate }}\" stays in the file.\n    - name: redisHost\n      value: redis:6379\n"
        destination = "local/dapr/components/statestore.yaml"
        change_mode = "restart"
        left_delimiter = "[[deployify-template-off"
        right_delimiter = "deployify-template-off]]"
      }
      resources {
        cpu = 50
        memory = 64
      }
      lifecycle {
        hook = "prestart"
        sidecar = true
      }
    }
  }
}
