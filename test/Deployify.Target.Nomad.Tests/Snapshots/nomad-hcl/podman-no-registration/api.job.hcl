job "api" {
  namespace = "default"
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
    task "api" {
      driver = "podman"
      config {
        image = "registry.example.com/myapp/api:v1.0.0"
        network_mode = "host"
      }
      env = {
        "PLAIN" = "hello \"quoted\" %%{x} $${y}"
        "Odd.Key-Name" = "x"
        "DAPR_HTTP_PORT" = "3500"
        "DAPR_GRPC_PORT" = "50001"
      }
      template {
        data = "{{ with nomadVar \"nomad/jobs/api\" -}}\nConnectionStrings__db={{ (index . \"@@deployify-secrets-rev@@__ConnectionStrings__db\").Value | toJSON }}\n{{- end }}\n"
        destination = "secrets/deployify.env"
        env = true
        change_mode = "restart"
      }
      resources {
        cpu = 256
        memory = 256
      }
    }
    task "api-dapr" {
      driver = "podman"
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
