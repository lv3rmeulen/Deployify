job "api" {
  namespace = "apps"
  type = "service"
  datacenters = ["dc1", "dc2"]
  meta = {
    "deployify-managed" = "true"
  }
  group "api" {
    count = 1
    update {
      min_healthy_time = "30s"
      healthy_deadline = "10m"
      progress_deadline = "15m"
      auto_revert = false
    }
    network {
      mode = "host"
      port "http" {
        static = 8080
      }
      port "https" {
        static = 8443
      }
      port "dapr_http" {
        static = 3500
      }
      port "dapr_grpc" {
        static = 50001
      }
      port "dapr_metrics" {
        static = 9090
      }
    }
    service {
      name = "api"
      port = "http"
      provider = "consul"
      check {
        type = "http"
        path = "/healthz"
        interval = "15s"
        timeout = "1500ms"
        check_restart {
          limit = 3
          grace = "10m"
        }
      }
    }
    task "api" {
      driver = "docker"
      config {
        image = "registry.example.com/myapp/api:v1.0.0"
        network_mode = "host"
        auth {
          username = "ci"
          password = "$${secret.registry.password}"
          server_address = "https://registry.example.com"
        }
      }
      env = {
        "PLAIN" = "hello \"quoted\" %%{x} $${y}"
        "Odd.Key-Name" = "x"
        "DAPR_HTTP_PORT" = "3500"
        "DAPR_GRPC_PORT" = "50001"
      }
      template {
        data = "{{ $svc0 := \"\" }}{{ $pick0 := \"\" }}{{ range service \"pg\" }}{{ $hash := print (env \"NOMAD_ALLOC_ID\") .ID | sha256Hex }}{{ if gt $hash $pick0 }}{{ $pick0 = $hash }}{{ $svc0 = .Address }}{{ end }}{{ end }}{{ if eq $svc0 \"\" }}{{ range service \"pg|any\" }}{{ $hash := print (env \"NOMAD_ALLOC_ID\") .ID | sha256Hex }}{{ if gt $hash $pick0 }}{{ $pick0 = $hash }}{{ $svc0 = .Address }}{{ end }}{{ end }}{{ end }}{{ if eq $svc0 \"\" }}{{ with nomadVar \"nomad/jobs/api/api/api\" }}{{ end }}{{ end -}}\n{{ with nomadVar \"nomad/jobs/api\" -}}\nConnectionStrings__db={{ (index . \"@@deployify-secrets-rev@@__ConnectionStrings__db\").Value | replaceAll \"@@deployify-svc:pg@@\" $svc0 | toJSON }}\n{{- end }}\n"
        destination = "secrets/deployify.env"
        env = true
        change_mode = "restart"
      }
      secret "registry" {
        provider = "nomad"
        path = "nomad/jobs/api/api"
      }
      resources {
        cpu = 300
        memory = 512
      }
    }
    task "api-dapr" {
      driver = "docker"
      config {
        image = "daprio/daprd:latest"
        network_mode = "host"
        args = ["./daprd", "--app-id", "api-app", "--dapr-http-port", "3500", "--dapr-grpc-port", "50001", "--metrics-port", "9090", "--log-level", "info", "--app-port", "8080", "--resources-path", "/local/dapr/components", "--config", "/local/dapr/config.yaml"]
      }
      template {
        data = "apiVersion: dapr.io/v1alpha1\nkind: Component\nmetadata:\n  name: statestore\nspec:\n  type: state.redis\n  version: v1\n  metadata:\n    # Shipped as it is: \"{{ .NotATemplate }}\" stays in the file.\n    - name: redisHost\n      value: redis:6379\n"
        destination = "local/dapr/components/statestore.yaml"
        change_mode = "restart"
        left_delimiter = "[[deployify-template-off"
        right_delimiter = "deployify-template-off]]"
      }
      template {
        data = "apiVersion: dapr.io/v1alpha1\nkind: Configuration\nmetadata:\n  name: daprconfig\nspec:\n  tracing:\n    samplingRate: \"1\"\n"
        destination = "local/dapr/config.yaml"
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
