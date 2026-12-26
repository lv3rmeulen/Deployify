job "worker" {
  namespace = "apps"
  type = "service"
  datacenters = ["dc1", "dc2"]
  meta = {
    "deployify-managed" = "true"
  }
  group "worker" {
    count = 1
    update {
      min_healthy_time = "30s"
      healthy_deadline = "10m"
      progress_deadline = "15m"
      auto_revert = false
    }
    task "worker" {
      driver = "docker"
      config {
        image = "registry.example.com/myapp/worker:1"
        args = ["--mode", "fast", "--api", "http://localhost:8080"]
        auth {
          username = "ci"
          password = "$${secret.registry.password}"
          server_address = "https://registry.example.com"
        }
      }
      template {
        data = "{{ $svc0 := \"\" }}{{ $pick0 := \"\" }}{{ range service \"api\" }}{{ $hash := print (env \"NOMAD_ALLOC_ID\") .ID | sha256Hex }}{{ if gt $hash $pick0 }}{{ $pick0 = $hash }}{{ $svc0 = .Address }}{{ end }}{{ end }}{{ if eq $svc0 \"\" }}{{ range service \"api|any\" }}{{ $hash := print (env \"NOMAD_ALLOC_ID\") .ID | sha256Hex }}{{ if gt $hash $pick0 }}{{ $pick0 = $hash }}{{ $svc0 = .Address }}{{ end }}{{ end }}{{ end }}{{ if eq $svc0 \"\" }}{{ with nomadVar \"nomad/jobs/worker/worker/worker\" }}{{ end }}{{ end -}}\nAPI_URL={{ print \"http://\" $svc0 \":8080\" | toJSON }}\n"
        destination = "secrets/deployify.env"
        env = true
        change_mode = "restart"
      }
      secret "registry" {
        provider = "nomad"
        path = "nomad/jobs/worker/worker"
      }
      resources {
        cpu = 300
        memory = 512
      }
    }
  }
}
