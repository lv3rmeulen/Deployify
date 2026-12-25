job "web" {
  namespace = "mesh"
  type = "service"
  datacenters = ["dc1"]
  meta = {
    "deployify-managed" = "true"
  }
  group "web" {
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
      name = "web"
      port = "3000"
      check {
        type = "tcp"
        port = "3000"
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
              destination_name = "api"
              local_bind_port = 15000
            }
            upstreams {
              destination_name = "api-metrics"
              local_bind_port = 15001
            }
            upstreams {
              destination_name = "pg"
              local_bind_port = 15002
            }
          }
        }
      }
    }
    task "web" {
      driver = "docker"
      config {
        image = "registry.example.com/myapp/web:1"
        args = ["--api", "http://localhost:15000"]
      }
      env = {
        "NOMAD_UPSTREAM_ADDR_API" = "localhost:15000"
        "NOMAD_UPSTREAM_ADDR_API_METRICS" = "localhost:15001"
        "NOMAD_UPSTREAM_ADDR_PG" = "localhost:15002"
        "API_URL" = "http://localhost:15000"
      }
      resources {
        cpu = 256
        memory = 256
      }
    }
  }
}
