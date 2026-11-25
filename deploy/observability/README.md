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

    helm repo add grafana https://grafana.github.io/helm-charts

    helm repo add grafana-community https://grafana-community.github.io/helm-charts

    helm repo update

Create the monitoring namespace:

    kubectl apply -f deploy/observability/namespace.yaml

Create the Grafana administrator Secret:

    kubectl create secret generic grafana-admin \
      --namespace observability \
      --from-literal=admin-user=admin \
      --from-literal=admin-password="$(openssl rand -hex 32)"

Install kube-prometheus-stack first. This installs the Prometheus Operator and the ServiceMonitor CRD required for TaskTracker metrics discovery.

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
- The committed `kube-prometheus-stack` values configure the dashboard sidecar to watch ConfigMaps labelled `grafana_dashboard: "1"` in the `observability` namespace.
- The live `monitoring` release has not yet been upgraded with these Phase 8.5 values. Its current dashboard sidecar still watches both ConfigMaps and Secrets across all namespaces.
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

1. API scrape health based on the Prometheus `up` metric.
2. HTTP request rate grouped by endpoint.
3. Average HTTP response latency grouped by endpoint.
4. P95 HTTP response latency grouped by endpoint.
5. HTTP response rate grouped by status code.
6. Total HTTP requests over the selected time range.
7. Rolling seven-day API availability SLO.
8. Rolling seven-day API latency SLO.
9. API availability error-budget burn rates.
10. API latency error-budget burn rates.

The dashboard uses the Prometheus datasource provisioned by kube-prometheus-stack.

### Operational notes

- Dashboard definitions are version-controlled. Do not rely on manually created Grafana dashboards as the source of truth.
- Dashboard changes should be made in the JSON file and applied using `kubectl apply -k`.
- Kustomize generates a content hash in the ConfigMap name. Changes to the dashboard JSON therefore produce a new ConfigMap revision.
- The Grafana sidecar detects the new ConfigMap and reloads dashboard provisioning automatically. No Grafana restart is normally required.
- Current API traffic includes Kubernetes health probes. Request rates and latency therefore primarily reflect `/health/live` and `/health/ready` until representative application traffic is generated.
- After applying dashboard changes, remove obsolete hash-named ConfigMaps for the updated dashboard. `kubectl apply -k` creates the new revision but does not automatically delete previous revisions.

## Prometheus Scrape Discovery

Prometheus discovers TaskTracker metrics endpoints through Kubernetes
`ServiceMonitor` resources managed by the Prometheus Operator.

Each component has a dedicated ServiceMonitor and a component-specific
`app` label on its Kubernetes Service:

| Component | Service label | ServiceMonitor |
|---|---|---|
| API | `app: tasktracker-netpol-api` | `tasktracker-netpol-api` |
| PostgreSQL exporter | `app: tasktracker-netpol-postgres-exporter` | `tasktracker-netpol-postgres-exporter` |
| RabbitMQ | `app: tasktracker-netpol-rabbitmq` | `tasktracker-netpol-rabbitmq` |

The ServiceMonitor selector must match the corresponding Service's
metadata labels. Pod selectors alone are not sufficient because
ServiceMonitor discovers Services, not Pods directly.

Avoid using broad chart-wide labels as ServiceMonitor selectors.
Multiple Services can share those labels, causing multiple
ServiceMonitors to discover and scrape the same endpoints.

The component-specific selectors ensure each of the three configured
TaskTracker metrics endpoints is discovered by its intended ServiceMonitor,
avoiding duplicate scrapes. Verify discovery through Prometheus's
`/api/v1/targets` endpoint and confirm that all expected targets
report `up`.

## PostgreSQL Metrics

TaskTracker PostgreSQL is monitored using
[`postgres-exporter`](https://github.com/prometheus-community/postgres_exporter)
v0.20.1.

### Architecture

The exporter runs as a separate Kubernetes Deployment in the
`tasktracker-netpol` namespace.

- **Exporter:** `tasktracker-netpol-postgres-exporter`
- **Metrics endpoint:** `/metrics`, TCP port `9187`
- **Prometheus discovery:** ServiceMonitor
- **Scrape interval:** 30 seconds
- **Grafana dashboard:** `TaskTracker PostgreSQL`

The exporter connects to the existing PostgreSQL Service
`tasktracker-netpol-db:5432`. It does not modify the PostgreSQL
Deployment or its persistent volume.

### Database permissions and credentials

The exporter uses a dedicated PostgreSQL login role named
`postgres_exporter` with the `pg_monitor` predefined role.

The role has the monitoring privileges required to collect PostgreSQL
statistics without using the application's database credentials.

Credentials are stored in the Kubernetes Secret
`tasktracker-postgres-exporter-secret` in the `tasktracker-netpol`
namespace:

| Secret key | Purpose |
|---|---|
| `username` | PostgreSQL monitoring username |
| `password` | PostgreSQL monitoring password |

The exporter reads these credentials from mounted Secret files.
Credentials must not be committed to source control.

### Helm configuration

Exporter configuration is maintained separately from the chart's
default values in:

`deploy/observability/postgres-exporter/values.yaml`

Deploy or upgrade the exporter with:

```bash
helm upgrade tasktracker-netpol charts/tasktracker \
  --namespace tasktracker-netpol \
  --reuse-values \
  -f deploy/observability/postgres-exporter/values.yaml
```

The `--reuse-values` option preserves the existing release
configuration, including application image settings and existing PVC
claims.

### Network security

When NetworkPolicies are enabled:

- The exporter accepts metrics traffic from the `observability`
  namespace on TCP port `9187`.
- The exporter can reach PostgreSQL on TCP port `5432`.
- DNS traffic is allowed for service discovery.
- PostgreSQL accepts connections from the exporter in addition to
  the existing application workloads.
- The exporter does not require Kubernetes API access.

### Validation

Check exporter availability:

```bash
kubectl get pods -n tasktracker-netpol \
  -l app=tasktracker-netpol-postgres-exporter
```

Check PostgreSQL connectivity and exporter metrics:

```bash
kubectl exec -n tasktracker-netpol \
  deployment/tasktracker-netpol-postgres-exporter \
  -- sh -c 'wget -qO- http://127.0.0.1:9187/metrics | grep "^pg_up"'
```

Expected result:

```text
pg_up 1
```

Check the Prometheus target at **Status → Targets**. The
`tasktracker-netpol-postgres-exporter` target should be `UP`.

### Grafana dashboard

The `TaskTracker PostgreSQL` dashboard is provisioned from:

`deploy/observability/dashboards/postgresql.json`

It includes eight panels:

1. PostgreSQL availability
2. Active connections by database
3. Transaction rate (commits and rollbacks)
4. Database size
5. Database cache hit ratio
6. Current locks by database
7. Deadlock rate
8. Disk block read rate

Dashboard provisioning uses the existing Grafana dashboard sidecar
and the `grafana_dashboard=1` ConfigMap label.

All three TaskTracker dashboards are version-controlled:

- `TaskTracker API`
- `TaskTracker PostgreSQL`
- `TaskTracker RabbitMQ`

## RabbitMQ Metrics

RabbitMQ exposes Prometheus metrics through its native `rabbitmq_prometheus` plugin on TCP port `15692`, using the `/metrics` endpoint.

### Architecture

- RabbitMQ exposes metrics on TCP port `15692`.
- The Kubernetes Service exposes the metrics port.
- A ServiceMonitor discovers RabbitMQ in the `tasktracker-netpol` namespace.
- Prometheus scrapes the endpoint every 30 seconds.
- Metrics are collected directly from RabbitMQ; no separate exporter is required.

### Helm configuration

RabbitMQ monitoring is configured in:

`deploy/observability/rabbitmq/values.yaml`

The configuration enables the ServiceMonitor and defines its scrape interval and timeout.

The RabbitMQ Service and StatefulSet expose the metrics port through the Helm chart templates.

### Memory watermark configuration

RabbitMQ runs with a container memory limit of `1Gi`. Its default relative memory watermark (`0.6`) can be calculated against host-visible memory rather than the container's memory limit, resulting in an excessively high threshold.

The Helm chart therefore configures an absolute memory watermark of `644245094` bytes (approximately `614.4 MiB`), representing 60% of the container memory limit.

The configuration is maintained through:

- `rabbitmq.config.memoryHighWatermark` in the chart values.
- A dedicated ConfigMap mounted at `/etc/rabbitmq/conf.d/99-memory-watermark.conf`.
- A StatefulSet checksum annotation that triggers a rollout when the configuration changes.

The configuration was deployed to the `tasktracker-netpol` release and verified at runtime:

- Effective watermark: `{absolute,644245094}`.
- RabbitMQ memory usage after restart: approximately `0.138 GB`.
- Memory alarms: none.
- Pod readiness: `1/1`.
- Broker status: fully booted and running.

The absolute threshold is an initial operational setting and should be reviewed if the container memory limit changes.

### Network security

When NetworkPolicies are enabled:

- Prometheus in the `observability` namespace can scrape RabbitMQ on TCP port `15692`.
- The API and Notifications workloads can connect to RabbitMQ on TCP port `5672`.
- RabbitMQ egress remains restricted to DNS.

### Validation

Check RabbitMQ Pod and Service:

```bash
kubectl get pods,svc -n tasktracker-netpol \
  -l app=tasktracker-netpol-rabbitmq
```

Check the metrics endpoint:

```bash
kubectl port-forward -n tasktracker-netpol \
  pod/tasktracker-netpol-rabbitmq-0 15692:15692
```

In another terminal:

```bash
curl -sS http://127.0.0.1:15692/metrics | head
```

Check the Prometheus target under **Status → Targets**. The `tasktracker-netpol-rabbitmq` target should be `UP`.

Important metrics include:

- `rabbitmq_queue_messages`
- `rabbitmq_queue_messages_ready`
- `rabbitmq_queue_messages_unacked`
- `rabbitmq_connections`
- `rabbitmq_channels`
- `rabbitmq_consumers`
- `rabbitmq_global_messages_received_total`
- `rabbitmq_global_messages_delivered_total`
- `rabbitmq_global_messages_acknowledged_total`
- `rabbitmq_process_resident_memory_bytes`
- `rabbitmq_disk_space_available_bytes`

### Grafana dashboard

The `TaskTracker RabbitMQ` dashboard is provisioned from:

`deploy/observability/dashboards/rabbitmq.json`

It contains nine panels:

1. Broker availability
2. Queue depth
3. Ready versus unacknowledged messages
4. Message throughput
5. Redelivered and dead-lettered message rates
6. Connections, channels, consumers, and queues
7. Memory usage and watermark
8. Available disk space and watermark
9. Broker alarms

Dashboard provisioning uses the existing Grafana dashboard sidecar and the `grafana_dashboard=1` ConfigMap label.

The dashboard was validated using an actual TaskTracker API request. RabbitMQ received and delivered the resulting outbox event, and the Notifications worker successfully processed and acknowledged it. Prometheus subsequently reported zero ready and unacknowledged messages.

## Alerting and notification delivery

Prometheus alert rules are maintained in:

`deploy/observability/kube-prometheus-stack/rules/tasktracker-alerts.yaml`

The current TaskTracker API alerts cover:

- API availability
- HTTP 5xx error rate
- Average HTTP response latency

The alert rules are managed through the Prometheus Operator using
`PrometheusRule` resources.

### PostgreSQL alerts

PostgreSQL health and availability are monitored through the
`postgres-exporter` ServiceMonitor in the `tasktracker-netpol`
namespace.

The following Prometheus alerts are configured:

| Alert | Condition | Severity |
|---|---|---|
| `TaskTrackerPostgreSQLDown` | PostgreSQL exporter reports `pg_up == 0` | critical |
| `TaskTrackerPostgreSQLExporterDown` | Prometheus cannot scrape the PostgreSQL exporter, or its target is absent | critical |
| `TaskTrackerPostgreSQLConnectionsHigh` | Connection usage exceeds 80% of `max_connections` for 5 minutes | warning |
| `TaskTrackerPostgreSQLDeadlocks` | One or more deadlocks are detected within a 5-minute window | warning |

The connection usage calculation excludes PostgreSQL template
databases (`template0` and `template1`).

The database availability and exporter availability alerts are
separate: the former detects database connectivity failures reported
by the exporter, while the latter detects failures of the exporter
scrape target itself.

The rules were validated using `promtool check rules` and confirmed
as loaded and healthy in Prometheus. All four alerts initially
evaluated as inactive with no evaluation errors.

### RabbitMQ alerts

RabbitMQ availability and message-processing health are monitored
through the RabbitMQ ServiceMonitor in the `tasktracker-netpol`
namespace.

The following Prometheus alerts are configured:

| Alert | Condition | Severity |
|---|---|---|
| `TaskTrackerRabbitMQDown` | Prometheus cannot scrape the RabbitMQ metrics endpoint, or its target is absent | critical |
| `TaskTrackerRabbitMQMemoryAlarm` | RabbitMQ memory watermark alarm is active | critical |
| `TaskTrackerRabbitMQDiskAlarm` | RabbitMQ free disk space watermark alarm is active | critical |
| `TaskTrackerRabbitMQQueueBacklog` | More than 100 messages are ready for delivery for 5 minutes | warning |
| `TaskTrackerRabbitMQUnackedMessagesHigh` | More than 100 delivered messages remain unacknowledged for 5 minutes | warning |

The queue backlog and unacknowledged message expressions aggregate
the available RabbitMQ queue metrics. The current exporter metrics
do not expose queue or virtual-host labels, so these alerts monitor
aggregate message counts rather than individual queues.

The queue thresholds are initial operational thresholds and may
need adjustment as workload behavior is observed.

The rules were validated using `promtool check rules` and confirmed
as loaded and healthy in Prometheus. All five alerts initially
evaluated as inactive with no evaluation errors.

### Kubernetes workload alerts

Kubernetes workload health and container resource pressure are
monitored through kube-state-metrics and cAdvisor metrics in the
`tasktracker-netpol` namespace.

The following Prometheus alerts are configured:

| Alert | Condition | Severity |
|---|---|---|
| `TaskTrackerContainerRestarting` | A TaskTracker container has restarted during the last 10 minutes | warning |
| `TaskTrackerContainerCrashLooping` | A TaskTracker container remains in `CrashLoopBackOff` for 2 minutes | critical |
| `TaskTrackerDeploymentUnavailable` | A Deployment has fewer available replicas than desired for 5 minutes | critical |
| `TaskTrackerRabbitMQStatefulSetUnavailable` | RabbitMQ has fewer ready StatefulSet replicas than desired for 5 minutes | critical |
| `TaskTrackerContainerMemoryHigh` | Container memory working set exceeds 85% of its configured limit for 5 minutes | warning |
| `TaskTrackerContainerCPUHigh` | Container CPU usage exceeds 80% of its configured limit for 10 minutes | warning |

The restart and CrashLoopBackOff alerts cover the API,
PostgreSQL, Notifications worker, PostgreSQL exporter, and
RabbitMQ containers. Deployment availability is monitored for
the TaskTracker Deployments, while RabbitMQ availability is
monitored separately through its StatefulSet metrics.

CPU and memory percentage alerts cover containers with
configured resource limits: the API, Notifications worker,
PostgreSQL exporter, and RabbitMQ. PostgreSQL currently has no
configured CPU or memory limits, so it is excluded from these
percentage-based resource alerts. It remains covered by the
workload health alerts.

CPU usage is calculated using the rate of
`container_cpu_usage_seconds_total` over 5 minutes. Memory
usage uses `container_memory_working_set_bytes`. Both are
compared with the corresponding Kubernetes container resource
limits.

The resource thresholds are initial operational thresholds
and may need adjustment as workload behavior is observed.

The rules were validated using `promtool check rules` and
confirmed as loaded and healthy in Prometheus. All six alerts
initially evaluated as inactive with no evaluation errors.

### API service-level indicators and objectives (SLI/SLO)

The TaskTracker API is monitored using request-based Service-Level
Indicators (SLIs) and rolling seven-day Service-Level Objectives
(SLOs).

The SLIs cover the business API endpoints:

- `GET /api/tasks`
- `GET /api/tasks/{id}`
- `POST /api/tasks`
- `PUT /api/tasks/{id}`
- `DELETE /api/tasks/{id}`

Health endpoints and the Prometheus metrics endpoint are excluded
from these calculations.

#### SLI definitions

**Availability SLI**

The availability SLI measures the proportion of eligible API
requests that do not return an HTTP 5xx response.

HTTP 2xx and 4xx responses are considered available responses.
HTTP 5xx responses count against availability.

**Latency SLI**

The latency SLI measures the proportion of eligible API requests
completed within 512 milliseconds.

The Prometheus HTTP request duration histogram provides the
`le="0.512"` bucket used by this calculation.

Both SLIs are calculated as request ratios rather than uptime
percentages based on elapsed time.

#### SLO targets and error budgets

The following rolling seven-day objectives are defined:

| SLO | Target | Error budget |
|---|---:|---:|
| API availability | 99.5% | 0.5% of eligible requests may return HTTP 5xx |
| API latency | 95% within 512 ms | 5% of eligible requests may exceed 512 ms |

For example, with 100,000 eligible requests during a measurement
window:

- Availability permits up to 500 HTTP 5xx responses.
- Latency permits up to 5,000 requests exceeding 512 ms.

These are request-based error budgets, not downtime allowances.

#### Prometheus recording rules

The recording rules are maintained in:

`deploy/observability/kube-prometheus-stack/rules/tasktracker-alerts.yaml`

The `tasktracker-sli` group contains four recording rules:

| Recording rule | Measurement window | Purpose |
|---|---|---|
| `tasktracker:api_availability_ratio` | 5 minutes | Short-term availability indicator |
| `tasktracker:api_latency_within_512ms_ratio` | 5 minutes | Short-term latency indicator |
| `tasktracker:api_availability_ratio:7d` | 7 days | Rolling availability SLO measurement |
| `tasktracker:api_latency_within_512ms_ratio:7d` | 7 days | Rolling latency SLO measurement |

The five-minute indicators help inspect recent API behavior.
The seven-day indicators are used to evaluate the agreed SLO
targets.

The ratios are recorded as values between 0 and 1. For example,
`0.995` represents 99.5%.

When there is no eligible request traffic in a measurement
window, the corresponding ratio is undefined. Prometheus may
return `NaN` or no result, depending on the available time
series. This should not be interpreted as zero availability
or zero latency compliance.

#### Retention and measurement warm-up

Prometheus retention is configured for 14 days, with a TSDB
retention-size limit of 4 GB.

The retention period provides room for the seven-day SLO
measurement window and additional historical data. The size
limit may cause earlier deletion if storage usage reaches the
configured limit.

A complete seven-day measurement requires seven full days of
retained telemetry. During initial deployment, the seven-day
PromQL `increase()` calculations can return values based on
less than seven days of available samples.

Consequently, initial seven-day recording-rule values must be
treated as provisional until a complete measurement window
has accumulated. They must not be presented as a full
seven-day SLO result during this warm-up period.

The recording rules were validated with `promtool check rules`
and confirmed as loaded and healthy in Prometheus. Both
five-minute and seven-day recording rules evaluated without
errors.

#### Multi-window, multi-burn-rate alerting

The `tasktracker-sli` group also contains multi-window, multi-burn-rate alerts for API availability and latency.

A burn rate expresses how quickly an SLO error budget is being consumed:

`burn rate = observed error ratio / allowed error ratio`

The configured error-budget fractions are:

- Availability: `0.005` (0.5%).
- Latency: `0.05` (5%).

Eight additional recording rules calculate burn rates for four measurement windows (`1h`, `5m`, `6h`, and `30m`) for each SLI.

**Alert conditions**

| Alert | Long window | Short window | Burn-rate threshold | Severity | `for` |
|---|---:|---:|---:|---|---:|
| `TaskTrackerAPIAvailabilityFastBurn` | 1h | 5m | 14.4x | Critical | 2m |
| `TaskTrackerAPIAvailabilitySustainedBurn` | 6h | 30m | 6x | Warning | 5m |
| `TaskTrackerAPILatencyFastBurn` | 1h | 5m | 14.4x | Critical | 2m |
| `TaskTrackerAPILatencySustainedBurn` | 6h | 30m | 6x | Warning | 5m |

Both the long-window and short-window burn rates must exceed the corresponding threshold. This helps distinguish rapid or sustained error-budget consumption from short-lived fluctuations.

**Request-volume gates**

To reduce noise from small request samples, each alert also requires a minimum number of eligible API requests:

- Fast-burn alerts: at least 10 requests in 5 minutes.
- Sustained-burn alerts: at least 30 requests in 30 minutes.

These are initial operational thresholds and may need adjustment as representative workload traffic is observed.

**Low-traffic considerations**

Burn-rate measurements are undefined when there is no usable request traffic in the measurement window. Prometheus may return `NaN` or no result in this situation.

The availability burn-rate recording rules treat an absent HTTP 5xx numerator as zero when a request-rate denominator exists. This correctly represents traffic with no observed 5xx responses without treating a window with no traffic as zero burn.

The request-volume gates can delay or suppress burn-rate alerts for low-volume services. They do not prove that an idle API is available. A separate synthetic availability check would be needed to monitor service availability independently of incoming business traffic.

**Validation**

The four alerts and eight burn-rate recording rules were validated with `promtool check rules`, accepted by the Kubernetes API through server-side dry-run, and applied to the cluster.

Prometheus subsequently loaded and evaluated all four alerts successfully. At validation time, all four had `health: ok`, no evaluation errors, and an inactive state under the observed workload.

This verifies rule loading and evaluation; a firing-and-recovery lifecycle test for these specific burn-rate alerts has not been performed.

### HTTP 5xx response semantics

The TaskTracker API uses different HTTP status codes for different failure conditions:

- **500 Internal Server Error:** An unhandled application exception. The ASP.NET Core exception handler converts unhandled exceptions into HTTP 500 responses.
- **503 Service Unavailable:** The API readiness endpoint (`/health/ready`) returns 503 when it cannot establish database connectivity. This is intentional: the application should not be considered ready when its database dependency is unavailable.

During HTTP 5xx alert testing, HTTP 503 responses were also observed where HTTP 500 responses had initially been expected.

The observed 503 responses and the intentional readiness behavior should not be assumed to have the same cause. The exact origin of every 503 observed during failure injection was not established.

The Prometheus HTTP 5xx alert matches all 5xx status codes (`code=~"5.."`) on application endpoints, while excluding `/health/...` and `/metrics`. Consequently, application endpoint responses with status 500 or 503 are counted, but readiness-probe 503 responses are excluded.

### Alertmanager webhook receiver

Alertmanager sends notifications to a dedicated ASP.NET Core service:

- **Deployment:** `tasktracker-alert-receiver`
- **Namespace:** `observability`
- **Service:** `tasktracker-alert-receiver`
- **Endpoint:** `/api/alerts`
- **Port:** TCP `8080`
- **Service type:** ClusterIP

The receiver is a separate application from the TaskTracker API and
the business Notifications worker. It accepts Alertmanager webhook
payloads and logs them through structured application logging.

The receiver is internal to the Kubernetes cluster and is not
exposed through an external Ingress or LoadBalancer.

Alertmanager configuration is maintained in:

`deploy/observability/kube-prometheus-stack/alertmanager-values.yaml`

The default route sends alerts to `tasktracker-webhook`.
The `Watchdog` alert is explicitly routed to the `null` receiver.
Webhook notifications include resolved events
(`send_resolved: true`).

### Webhook delivery validation

A temporary PrometheusRule can be used to verify the complete
notification path:

`deploy/observability/alert-receiver/webhook-test-rule.yaml`

Its alert expression can be changed between:

```yaml
expr: vector(1)
```

to trigger a firing notification, and:

```yaml
expr: vector(0) > 0
```

to resolve the alert.

The test verifies:

1. Prometheus discovers and evaluates the PrometheusRule.
2. Alertmanager receives the firing or resolved alert.
3. Alertmanager selects the webhook receiver.
4. The receiver accepts the HTTP request.
5. The receiver logs the Alertmanager notification payload.

The test should be removed from the cluster after validation.
The manifest is retained in Git as a reproducible test fixture.

Alertmanager uses a 30-second group wait and a 5-minute group
interval. Notification delivery, especially resolution
notifications, may therefore be delayed by these grouping settings.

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

The following components use PersistentVolumeClaims:

| Component | Claim capacity |
|---|---:|
| TaskTracker PostgreSQL | 1 Gi |
| RabbitMQ | 2 Gi |
| Prometheus | 5 Gi |
| Grafana | 1 Gi |
| Alertmanager | 1 Gi |
| Loki | 10 Gi |
| Tempo | 10 Gi |

The claims use the `standard` StorageClass, backed by
node-local storage in the kind cluster.

Tempo uses local filesystem trace storage with a configured
72-hour retention period. Prometheus retention is configured
for 14 days, subject to its 4 GB TSDB size limit.

Node-local storage is not highly available. Loss or recreation
of the kind node can result in data loss. No automated backup
or restore process is provided by this learning environment.

Two legacy retained PVCs (`tasktracker-postgres-pvc` and
`tasktracker-rabbitmq-pvc`) are currently Pending, have no
bound PVs, and are not used by the active workloads.
They are cleanup candidates, but should be inspected before
any deletion.

Uninstalling Helm releases should not be treated as a
database or metrics-data cleanup operation.

Inspect PVCs and PVs before any storage cleanup.

## Deployment status and configuration caveats

Some Phase 8.5 resource and security improvements are committed in Git
but have not yet been applied to the running releases.

- **PostgreSQL:** The committed TaskTracker chart values define resource
  requests of 100m CPU and 128Mi memory, and limits of 500m CPU and
  512Mi memory. These settings have not yet been deployed to the
  `tasktracker-netpol` release.

- **Grafana sidecars:** Resource limits and requests, ConfigMap-only
  discovery, and namespace scoping are proposed in the committed
  kube-prometheus-stack values. The `monitoring` release has not yet
  been upgraded with these settings.

- **kube-state-metrics:** The committed values omit the Secret
  collector. The running deployment still collects Secret metrics;
  this change has not yet been deployed.

- **Loki:** The rule sidecar is disabled in the committed values and
  this change has been deployed and verified.

- **Grafana RBAC and datasource discovery:** Treat the proposed
  namespaced RBAC and datasource namespace settings as unverified
  until the relevant chart templates have been rendered and checked.

## Removal

Removal is intentionally not automated in this documentation.

Inspect Helm releases and persistent storage before
removing monitoring components.
