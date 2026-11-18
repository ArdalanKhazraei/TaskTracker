# TaskTracker Observability

This directory contains the Kubernetes monitoring infrastructure
for the TaskTracker learning environment.

## Components

| Component | Purpose |
|---|---|
| Metrics Server | Kubernetes CPU and memory resource metrics |
| Prometheus | Metrics collection and time-series storage |
| Prometheus Operator | Manages Prometheus resources |
| Grafana | Metrics visualization and dashboards |
| Alertmanager | Alert grouping and notification routing |
| kube-state-metrics | Kubernetes object-state metrics |
| Node Exporter | Host-level system metrics |

## Namespaces

- Metrics Server: kube-system
- Remaining monitoring stack: observability

## Pinned versions

| Component | Chart version | Chart app version | Deployed image version |
|---|---|---|---|
| Metrics Server | 3.14.0 | 0.9.0 | 0.9.1 |
| kube-prometheus-stack | 93.3.1 | 0.95.2 | Multiple component images |

Metrics Server's image version is explicitly overridden
because chart 3.14.0 defaults to application version 0.9.0.

## Prerequisites

- Kubernetes cluster
- kubectl
- Helm 3
- OpenSSL
- A StorageClass named standard

## Installation

Add the Helm repositories:

    helm repo add metrics-server https://kubernetes-sigs.github.io/metrics-server/

    helm repo add prometheus-community https://prometheus-community.github.io/helm-charts

    helm repo update

Create the monitoring namespace:

    kubectl apply -f deploy/observability/namespace.yaml

Create the Grafana administrator Secret:

    kubectl create secret generic grafana-admin \
      --namespace observability \
      --from-literal=admin-user=admin \
      --from-literal=admin-password="$(openssl rand -hex 32)"

Install kube-prometheus-stack first. This installs the Prometheus Operator
and the ServiceMonitor CRD required by Metrics Server.

    helm upgrade --install monitoring prometheus-community/kube-prometheus-stack \
      --version 93.3.1 \
      --namespace observability \
      --values deploy/observability/kube-prometheus-stack/values.yaml \
      --wait \
      --timeout 10m

Install Metrics Server:

    helm upgrade --install metrics-server metrics-server/metrics-server \
      --version 3.14.0 \
      --namespace kube-system \
      --values deploy/observability/metrics-server/values.yaml \
      --wait \
      --timeout 5m

## Access

Grafana:

    kubectl port-forward -n observability svc/monitoring-grafana 3000:80

Open:

    http://localhost:3000

Username:

    admin

Retrieve the generated password:

    kubectl get secret grafana-admin -n observability \
      -o jsonpath='{.data.admin-password}' | base64 -d

Prometheus:

    kubectl port-forward -n observability \
      svc/monitoring-kube-prometheus-prometheus 9090:9090

Open:

    http://localhost:9090

## Grafana dashboards

Grafana dashboards are managed declaratively in Git and provisioned automatically through the Grafana Kubernetes sidecar.

### TaskTracker API dashboard

The TaskTracker API dashboard is stored at:

`deploy/observability/dashboards/tasktracker-api.json`

It is provisioned using a Kustomize ConfigMap generator:

- `deploy/observability/dashboards/kustomization.yaml` generates a ConfigMap from the dashboard JSON.
- The generated ConfigMap receives the label `grafana_dashboard: "1"`.
- The Grafana dashboard sidecar watches ConfigMaps with this label across namespaces.
- When a dashboard ConfigMap changes, the sidecar writes the JSON to Grafana's provisioning directory and triggers a dashboard reload.

Apply or update the dashboard:

```bash
kubectl apply -k deploy/observability/dashboards
```

Verify the generated ConfigMap:

```bash
kubectl get configmaps -n observability \
  -l grafana_dashboard=1
```

Verify dashboard provisioning:

```bash
kubectl logs monitoring-grafana-0 -n observability \
  -c grafana-sc-dashboard --since=5m
```

The dashboard is available in Grafana under **Dashboards → TaskTracker API**.

### Dashboard panels

The dashboard currently includes:

1. API availability based on the Prometheus `up` metric.
2. HTTP request rate grouped by endpoint.
3. Average HTTP response latency grouped by endpoint.
4. P95 HTTP response latency grouped by endpoint.
5. HTTP response rate grouped by status code.
6. Total HTTP requests over the selected time range.

The dashboard uses the Prometheus datasource provisioned by kube-prometheus-stack.

### Operational notes

- Dashboard definitions are version-controlled. Do not rely on manually created Grafana dashboards as the source of truth.
- Dashboard changes should be made in the JSON file and applied using `kubectl apply -k`.
- Kustomize generates a content hash in the ConfigMap name. Changes to the dashboard JSON therefore produce a new ConfigMap revision.
- The Grafana sidecar detects the new ConfigMap and reloads dashboard provisioning automatically. No Grafana restart is normally required.
- Current API traffic includes Kubernetes health probes. Request rates and latency therefore primarily reflect `/health/live` and `/health/ready` until representative application traffic is generated.

## Development security considerations

Metrics Server uses --kubelet-insecure-tls because this
kind environment may use kubelet serving certificates that
cannot be validated by Metrics Server.

The Metrics Server APIService also uses the chart's default
self-signed serving certificate configuration.

These settings are specific to this local learning environment
and must not be copied into production deployments without
appropriate certificate validation.

Grafana credentials are stored in a Kubernetes Secret
and must never be committed to Git.

## Persistence

Prometheus, Grafana and Alertmanager use PersistentVolumeClaims
with the standard StorageClass.

Uninstalling Helm releases should not be treated as a
database or metrics-data cleanup operation.

Inspect PVCs and PVs before any storage cleanup.

## Removal

Removal is intentionally not automated in this documentation.

Inspect Helm releases and persistent storage before
removing monitoring components.
