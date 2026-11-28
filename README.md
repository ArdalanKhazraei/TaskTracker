# TaskTracker

TaskTracker is a Kubernetes-deployed, event-driven task management application built with **ASP.NET Core 10, PostgreSQL, RabbitMQ, Docker and Helm**.

What began as a CRUD API has grown into a practical platform for exploring modern application and Kubernetes engineering: independently deployed services, reliable asynchronous messaging, database migrations, container hardening, network isolation, secret management, observability, alerting, CI/CD and workload operations.

This repository is both an application and a hands-on infrastructure project. Its manifests and deployment configuration are intended to be read, rendered, tested and operated—not just treated as opaque deployment files.

## Contents

- [System overview](#system-overview)
- [Architecture and request flow](#architecture-and-request-flow)
- [Services and responsibilities](#services-and-responsibilities)
- [Data and messaging](#data-and-messaging)
- [HTTP API](#http-api)
- [Technology stack](#technology-stack)
- [Repository layout](#repository-layout)
- [Kubernetes and Helm](#kubernetes-and-helm)
- [Security](#security)
- [Observability and operations](#observability-and-operations)
- [CI/CD](#cicd)
- [Local development](#local-development)
- [Deployment documentation](#deployment-documentation)
- [Current scope and limitations](#current-scope-and-limitations)

## System overview

The application is composed of three application-side .NET projects and supporting infrastructure:

| Component | Responsibility |
|---|---|
| **TaskTracker API** | Exposes the task CRUD HTTP API, persists task data, writes outbox events and publishes pending events asynchronously. |
| **TaskTracker Notifications** | Consumes `TaskCreated` messages from RabbitMQ and records processed task IDs to prevent duplicate processing. |
| **TaskTracker.Contracts** | Holds the event contract shared by the API and worker, plus the shared `ActivitySource` used for messaging trace context. |
| **TaskTracker Alert Receiver** | Accepts Alertmanager webhook notifications and writes their payloads to structured application logs. |
| **PostgreSQL** | Stores tasks, outbox messages and the Notifications worker's processed-message records. |
| **RabbitMQ** | Transports application events between the API's outbox publisher and the Notifications consumer. |

The primary application workloads are deployed in Kubernetes using the Helm chart at `charts/tasktracker`. PostgreSQL and RabbitMQ can be deployed by that chart alongside the application. The observability platform and supporting security integrations are configured separately.

## Architecture and request flow

### High-level application architecture

```mermaid
flowchart TB
    Client["HTTP client"]
    API["TaskTracker API"]
    DB[("PostgreSQL")]
    Outbox["OutboxPublisher<br/>hosted service"]
    MQ["RabbitMQ"]
    Worker["TaskTracker Notifications<br/>background worker"]
    Processed[("Notifications<br/>processed-task store")]

    Client -->|"REST /api/tasks"| API
    API -->|"Task + outbox event<br/>one transaction"| DB
    Outbox -->|"Poll pending events"| DB
    Outbox -->|"Publish confirmed message"| MQ
    MQ -->|"TaskCreated event"| Worker
    Worker -->|"Idempotency record"| Processed
```

### Creating a task

A successful `POST /api/tasks` follows this sequence:

1. The API receives and validates the request.
2. It opens a PostgreSQL transaction.
3. EF Core inserts the task and obtains its database-generated ID.
4. The API creates a `TaskCreatedNotification` and serializes it into an outbox record.
5. The task and outbox record are committed together.
6. The HTTP request can return successfully without waiting for RabbitMQ to be available.

The API's `OutboxPublisher` is a hosted background service. It polls for unprocessed outbox records, publishes them to RabbitMQ using publisher confirmations, and marks successfully published records as processed.

The publisher uses PostgreSQL row locking with `FOR UPDATE SKIP LOCKED`. This allows multiple publisher instances to work on different records without selecting the same locked records. It does not guarantee strict global event ordering.

### Consuming an event

The Notifications worker:

1. Establishes a RabbitMQ connection and declares the required exchanges, queues and bindings.
2. Consumes messages with a prefetch count of one.
3. Deserializes the shared `TaskCreatedNotification` contract.
4. Attempts to insert the task ID into its processed-message table.
5. Skips and acknowledges a duplicate task event.
6. Logs successful processing and acknowledges the message.

A database uniqueness constraint on the processed task ID provides the idempotency check.

### Delivery and failure handling

The messaging topology includes:

- A durable direct exchange for application events.
- A durable task-created queue.
- A dead-letter exchange and dead-letter queue.
- A retry exchange and retry queue.

The consumer uses a delayed retry queue with a message TTL. After the configured retry limit, a failed message is rejected without requeueing and is routed to the dead-letter queue. Invalid JSON messages are also sent to the dead-letter path.

The publisher and consumer enable RabbitMQ automatic connection recovery. Publisher confirmations are used when sending outbox events.

**Delivery is not exactly-once.** A process can fail after RabbitMQ accepts a message but before the corresponding outbox record is marked processed. Such a message can be published again. The consumer's idempotency store is therefore important: the design aims for reliable at-least-once delivery with duplicate-safe processing, rather than claiming exactly-once delivery.

## Services and responsibilities

### TaskTracker API

Project: `TaskTracker.csproj`  
Entry point: `Program.cs`  
Controller: `Controllers/TasksController.cs`

The API is an ASP.NET Core controller-based application using:

- Entity Framework Core and the Npgsql PostgreSQL provider.
- Request and update DTOs in `Contracts/`.
- `TaskItem` as the task entity.
- A `TaskTrackerDbContext` containing task and outbox sets.
- Correlation ID middleware.
- Prometheus HTTP metrics.
- OpenTelemetry tracing and OTLP export.
- Liveness and readiness endpoints.

The API also supports a dedicated `--migrate` execution mode. In that mode it applies pending EF Core migrations and exits instead of starting the web server. The Helm chart uses this mode in its migration Job. Normal API startup does not automatically apply database migrations.

### TaskTracker Notifications

Project: `TaskTracker.Notifications/`

This is a separately built and deployed ASP.NET Core application. Its hosted `TaskCreatedConsumer` performs the asynchronous message-processing work. A small HTTP surface exposes liveness and readiness endpoints for Kubernetes.

The worker uses a PostgreSQL-backed `ProcessedTaskStore` in the `notifications` schema. The table `notifications.processed_task_created` records task IDs already processed.

The current implementation is a demonstration of reliable event consumption and idempotency. It logs the task details; it does **not** yet send email, push notifications or other external notifications.

### TaskTracker.Contracts

Project: `TaskTracker.Contracts/`

The shared project contains:

- `TaskCreatedNotification`, the message contract exchanged between the API and Notifications worker.
- `TaskTrackerActivitySource`, the shared OpenTelemetry activity source.

The services are independently deployable, but currently have a build-time project dependency on this shared contracts assembly.

### TaskTracker Alert Receiver

Project: `TaskTracker.AlertReceiver/`

This small ASP.NET Core application exposes:

- `GET /health`
- `POST /api/alerts`

The webhook endpoint reads the Alertmanager request body, logs the payload and returns an acknowledgement response. It is an operational notification receiver, separate from the business Notifications worker and separate from the TaskTracker API.

Its Kubernetes deployment and Service are in `deploy/observability/alert-receiver/`.

## Data and messaging

### PostgreSQL databases

The bundled chart deploys one PostgreSQL server. The API and Notifications worker use separate connection-string configuration, but the deployment guide's example configuration points both at the same PostgreSQL server and database.

Their logical data ownership is distinct:

| Data | Owner | Purpose |
|---|---|---|
| Tasks | TaskTracker API | Task CRUD records. |
| Outbox messages | TaskTracker API | Durable event records waiting to be published or already published. |
| `notifications.processed_task_created` | Notifications worker | Duplicate detection for consumed task-created events. |

The API schema is managed by EF Core migrations in `Migrations/`. The Notifications worker creates its small processed-message table during worker initialization using `ProcessedTaskStore`; it is not part of the API's EF Core migration set.

Sharing one PostgreSQL server means the two data stores do not have independent infrastructure failure domains.

### Outbox lifecycle

Outbox records contain:

- Event ID and event type.
- Serialized event payload.
- UTC occurrence time.
- Processing timestamp.
- Attempt count and last error.
- Correlation ID.
- W3C trace parent and trace state.

The publisher records failed attempts and leaves failed messages pending for a later attempt. It holds a database transaction and row locks while publishing a batch. This is a deliberate reliability trade-off with operational implications.

There is currently no automated outbox retention or archival policy.

### RabbitMQ topology

The exchange, routing keys, queue names, retry settings and credentials are configurable through application configuration and Helm values. The default chart values define the application event exchange as `tasktracker.events` and the task-created routing key as `task.created`.

The chart values also configure dead-letter and retry topology. The consumer declares its queues and bindings at startup, so the broker topology is established by the application as well as provisioned with the broker workload.

## HTTP API

The task endpoints are served under `/api/tasks`.

| Method | Endpoint | Purpose |
|---|---|---|
| `GET` | `/api/tasks` | List tasks, newest first. |
| `GET` | `/api/tasks/{id}` | Retrieve a task by ID. |
| `POST` | `/api/tasks` | Create a task and its outbox event. |
| `PUT` | `/api/tasks/{id}` | Update a task. |
| `DELETE` | `/api/tasks/{id}` | Delete a task. |

The controller uses `CreateTaskRequest` and `UpdateTaskRequest` request contracts. Creating a task returns `201 Created` with a location pointing to the created resource. Updating and deleting an existing task return `204 No Content`; missing task IDs return `404 Not Found`.

Additional endpoints:

| Endpoint | Service | Purpose |
|---|---|---|
| `/health/live` | API | Process liveness. |
| `/health/ready` | API | Database connectivity readiness. |
| `/metrics` | API | Prometheus metrics endpoint. |
| `/health/live` | Notifications | Worker process liveness. |
| `/health/ready` | Notifications | Consumer readiness state. |
| `/health` | Alert Receiver | Receiver health. |
| `/api/alerts` | Alert Receiver | Alertmanager webhook endpoint. |

The API readiness check attempts database connectivity and returns `503` when the database cannot be reached. Notifications readiness remains false until its processed-message store has initialized and the RabbitMQ consumer has started; connection shutdown or recovery failures also affect readiness.

The API adds or accepts an `X-Correlation-ID` request header, validates supplied values, returns the selected ID in the response and includes it in logging scopes. The outbox stores the correlation ID and W3C trace context so asynchronous publishing and consumption can be correlated with the originating HTTP request.

## Technology stack

| Area | Technologies |
|---|---|
| Application runtime | .NET 10, ASP.NET Core |
| Language | C# |
| Persistence | PostgreSQL 17, Entity Framework Core, Npgsql |
| Messaging | RabbitMQ 4, RabbitMQ.Client |
| Containers | Docker, multi-stage Dockerfiles |
| Kubernetes | Kubernetes, kind |
| Packaging and deployment | Helm 3 |
| Metrics | Prometheus, Prometheus Operator, prometheus-net, exporters |
| Dashboards | Grafana |
| Logs | Grafana Alloy, Loki |
| Traces | OpenTelemetry, OTLP, Grafana Tempo |
| Alerting | PrometheusRule, Alertmanager, webhook receiver |
| Secrets | HashiCorp Vault, External Secrets Operator |
| CI/CD | GitHub Actions, GitHub Container Registry |
| Image assessment | Trivy |

Exact dependency and chart versions are defined in the project files, Helm values and deployment configuration. Consult those files when reproducing a specific environment.

## Repository layout

```text
.
├── Controllers/                 # REST API controllers
├── Contracts/                   # API request DTOs
├── Data/                        # EF Core DbContext
├── Migrations/                  # EF Core migration history
├── Middleware/                  # Correlation ID middleware
├── Models/                      # Domain entities
├── Outbox/                      # Outbox entity and publisher
├── TaskTracker.Contracts/       # Shared event and telemetry contracts
├── TaskTracker.Notifications/   # RabbitMQ consumer worker
├── TaskTracker.AlertReceiver/   # Alertmanager webhook receiver
├── TaskTracker.Tests/           # Automated test project
├── charts/tasktracker/          # Main application Helm chart
├── k8s/                         # Kubernetes manifests and learning labs
│   └── workloads/
│       ├── daemonset-lab/
│       ├── edge-lab/
│       ├── jobs-lab/
│       ├── statefulset-lab/
│       └── storage-lab/
├── deploy/
│   ├── external-secrets/        # Vault / ESO integration manifests
│   ├── observability/           # Monitoring, logging, tracing and alerting
│   └── vault/                   # Vault Helm values
├── .github/workflows/           # CI/CD workflow
├── Dockerfile                   # API multi-stage image build
├── ARCHITECTURE.md              # Detailed architecture notes
├── deploy/README.md             # Application deployment guide
└── deploy/observability/README.md
                                # Observability deployment guide
```

### Kubernetes learning manifests

The `k8s/` directory contains the original application and infrastructure manifests as well as focused workload labs:

- **StatefulSet lab:** a StatefulSet and its Service.
- **DaemonSet lab:** node-level workload scheduling.
- **Jobs lab:** one-off, retrying, parallel and scheduled Jobs.
- **Storage lab:** PVC-backed storage and a writer Pod.
- **Edge lab:** Ingress, Gateway API resources and Traefik values.

These manifests are useful learning and experimentation resources. They are not all part of the main Helm release and should not be assumed to be installed in the application namespace.

The root-level NetworkPolicy YAML files are also standalone learning/security manifests. The chart has its own configurable NetworkPolicy templates.

## Kubernetes and Helm

### Main chart

The application chart is located at `charts/tasktracker/`. It templates the API and Notifications Deployments and Services, PostgreSQL, RabbitMQ, persistent claims, the API migration Job, ServiceAccounts, optional ServiceMonitors and optional NetworkPolicies.

The chart supports bundled PostgreSQL and RabbitMQ, existing Kubernetes Secrets, configurable images and replicas, resource requests and limits, probes, API TLS settings, and optional PostgreSQL exporter configuration.

The chart's default values are a development-oriented baseline. Environment-specific overrides include:

| Values file | Purpose |
|---|---|
| `values.yaml` | Chart defaults. |
| `values-dev.yaml` | Small development override. |
| `values-prod.yaml` | Production-oriented API and worker replica counts, image tags and resource sizing. |
| `values-netpol.yaml` | Isolated NetworkPolicy test deployment with dedicated resource names, Secrets, TLS and storage claims. |

The production values currently configure three API replicas and two Notifications replicas, using version `2.8.0` images from GHCR. PostgreSQL and RabbitMQ remain single-instance bundled workloads: scaling the application replicas does not make the database or broker highly available.

### Database migration Job

The chart defines `tasktracker-api-migrations` as a Helm `pre-install,pre-upgrade` hook. It runs the API image with `--migrate`.

Because a Helm pre-install hook runs before ordinary chart resources are created, a fresh installation with bundled PostgreSQL requires a staged installation:

1. Install the chart with API and Notifications disabled.
2. Wait for PostgreSQL and RabbitMQ to become ready.
3. Upgrade the release with the application workloads enabled.

This sequence is documented in detail in [`deploy/README.md`](deploy/README.md). It is important to follow the documented process rather than assuming a single fresh `helm install` will bring up the database before the migration hook.

### Storage

The chart defines persistent storage for PostgreSQL and RabbitMQ. The observability stack also uses persistent claims for Prometheus, Grafana, Alertmanager, Loki and Tempo.

The local kind environment uses a `standard` StorageClass backed by node-local storage. Persistent volumes protect data across some Pod lifecycle events; they are not backups and do not provide node-level high availability. Loss of the kind node can result in data loss.

Inspect PVCs, PVs and Helm releases before removing resources. Uninstalling a Helm release should not be treated as a data-cleanup or backup procedure.

### Network isolation

The main chart can render NetworkPolicies when `networkPolicy.enabled` is enabled. The isolated `values-netpol.yaml` profile is designed around the bundled, in-namespace PostgreSQL and RabbitMQ workloads.

The policy model allows only required application, database, broker, DNS and observability paths. External database or broker dependencies require corresponding policy changes and connectivity testing; the current policies should not be assumed to permit arbitrary external egress.

### Ingress and Gateway API

The edge learning lab contains examples for Kubernetes Ingress and Gateway API (`Gateway` and `HTTPRoute`) resources, alongside Traefik values. These are separate learning manifests rather than a claim that the main application chart automatically installs an ingress controller or exposes the API publicly.

## Security

Security configuration is implemented at multiple layers. The repository includes examples and configuration for:

- Non-root API and Notifications containers.
- `allowPrivilegeEscalation: false`.
- Dropping Linux capabilities.
- `RuntimeDefault` seccomp profiles.
- Read-only root filesystems for the application containers.
- Kubernetes ServiceAccounts with automatic token mounting disabled for application workloads.
- NetworkPolicies restricting workload ingress and egress.
- TLS termination in Kestrel using a separately provisioned Kubernetes TLS Secret.
- Vault KV v2 and External Secrets Operator integration.
- Kubernetes API encryption at rest for Secrets in the dedicated lab cluster.
- Trivy image assessment.

### Secrets

The Helm chart references pre-existing Kubernetes Secrets rather than embedding credentials in chart values. The deployment guide documents the expected Secret names and keys.

The External Secrets example under `deploy/external-secrets/` synchronizes values from Vault into Kubernetes Secrets. Its current resource names and namespace are specific to the `tasktracker-netpol` lab; it is an integration example, not a drop-in production configuration.

Never commit real credentials, private keys, certificates containing private key material, or populated environment files. Use a secret-management process to provision the required Kubernetes Secrets. The `.gitignore` and `.dockerignore` provide safeguards, but do not replace reviewing the files and build context before committing or publishing.

### TLS

The API chart supports optional Kestrel TLS. When enabled, the API listens on HTTP port `8080` and HTTPS port `8443`; the Kubernetes Service can expose HTTPS on port `443`. The certificate Secret is provisioned separately and mounted read-only. Certificate issuance, renewal and rotation are not managed by the application chart.

The lab configuration uses a dedicated CA and service DNS names in certificate Subject Alternative Names. Do not treat the lab certificate lifecycle as a production certificate-management solution.

### Environment-specific caveats

Some observability settings are intentionally tailored to kind. For example, the Metrics Server configuration uses `--kubelet-insecure-tls` as a development workaround for kubelet certificates. Review the observability guide and chart values before carrying these settings into another cluster.

## Observability and operations

The observability configuration is maintained separately under `deploy/observability/`.

| Component | Role |
|---|---|
| kube-prometheus-stack | Prometheus Operator, Prometheus, Alertmanager, Grafana and Kubernetes monitoring components. |
| PostgreSQL exporter | Exposes PostgreSQL health and database metrics. |
| RabbitMQ Prometheus plugin/exporter endpoint | Exposes broker and queue metrics. |
| Grafana Alloy | Discovers and collects Pod logs. |
| Loki | Stores and queries centralized logs. |
| Tempo | Receives and stores distributed traces through OTLP. |
| Metrics Server | Supplies Kubernetes resource metrics used by resource tooling and autoscaling integrations. |
| TaskTracker Alert Receiver | Receives Alertmanager webhook payloads. |

### Metrics and dashboards

Prometheus discovers application and infrastructure metrics through ServiceMonitors. The repository includes Grafana dashboard JSON for:

- TaskTracker API.
- PostgreSQL.
- RabbitMQ.

The alert rules cover API availability and HTTP 5xx behavior, latency, PostgreSQL availability and connection pressure, RabbitMQ availability and queue conditions, and Kubernetes workload health and resource pressure.

### SLI/SLO monitoring

The API rules define request-based service-level indicators for the business task endpoints. Health and metrics endpoints are excluded.

The configured rolling seven-day objectives are:

| Indicator | Target |
|---|---:|
| Availability | 99.5% of eligible requests do not return HTTP 5xx |
| Latency | 95% of eligible requests complete within 512 ms |

These are request-based objectives, not uptime percentages based on elapsed time. The rules also include multi-window, multi-burn-rate alerts and request-volume gates.

A full seven-day measurement window must accumulate before the seven-day results can be treated as complete. During initial warm-up, those values are provisional. Low traffic can also leave ratios or burn rates undefined; an idle service is not thereby proven healthy.

### Logs and traces

Alloy collects Pod logs from the configured application and observability namespaces and sends them to Loki. The API and Notifications worker use OpenTelemetry and export traces to Tempo over OTLP gRPC.

The API carries correlation IDs into outbox records and propagates W3C trace context through RabbitMQ message headers. The consumer extracts that context when creating its processing activity, connecting the asynchronous portion of the workflow to the originating request.

### Alert delivery

Prometheus alert rules are evaluated by Prometheus and notifications are routed through Alertmanager to the internal `tasktracker-alert-receiver` Service at `/api/alerts`. The receiver logs webhook payloads, including resolved notifications.

The observability guide documents alert rule coverage, dashboard details, validation procedures, storage and known configuration caveats.

See [`deploy/observability/README.md`](deploy/observability/README.md) for installation, access, dashboards, alerting, SLI/SLO details and operational procedures.

## CI/CD

The GitHub Actions workflow is defined in `.github/workflows/ci.yml`.

The workflow covers application build and test validation, API and Notifications image publication to GitHub Container Registry, tag-based GitHub Release creation, and an ephemeral kind deployment test on pushes to `master`.

The deployment validation job:

1. Pulls the commit-specific API and Notifications images.
2. Creates a temporary kind cluster.
3. Prepares persistent storage and temporary application Secrets.
4. Deploys PostgreSQL and RabbitMQ before enabling application workloads.
5. Deploys the API and Notifications services through Helm.
6. Waits for and inspects the migration Job.
7. Checks application rollouts.
8. Runs an HTTP smoke test against the API.
9. Exercises deployment and rollback validation as implemented in the workflow.

The CI kind cluster is disposable. This workflow does not deploy to or modify a developer's local kind cluster.

Images are published with commit-specific tags and release tags. The production values file uses explicit version tags rather than `latest`.

## Local development

### Prerequisites

For application development:

- .NET 10 SDK.
- Docker.
- A reachable PostgreSQL instance.
- A reachable RabbitMQ instance when exercising event publishing and consumption.

For Kubernetes deployment:

- A Kubernetes cluster (the project has been developed with kind).
- `kubectl`.
- Helm 3.
- A default StorageClass or explicitly configured persistent volumes.
- The required application configuration and Kubernetes Secrets.

### Build and test

From the repository root:

```bash
dotnet restore TaskTracker.csproj
dotnet build TaskTracker.csproj
```

Build the supporting projects:

```bash
dotnet build TaskTracker.Contracts/TaskTracker.Contracts.csproj
dotnet build TaskTracker.Notifications/TaskTracker.Notifications.csproj
dotnet build TaskTracker.AlertReceiver/TaskTracker.AlertReceiver.csproj
```

Run the test project:

```bash
dotnet test TaskTracker.Tests/TaskTracker.Tests.csproj
```

The current test project contains a test-runner smoke test. It should not be mistaken for comprehensive API, persistence or messaging integration coverage.

### Build container images

The Dockerfiles use multi-stage .NET builds. Build from the repository root so the Docker build context includes the shared contracts project:

```bash
docker build -f Dockerfile -t tasktracker-api:local .
docker build -f TaskTracker.Notifications/Dockerfile \
  -t tasktracker-notifications:local .
docker build -f TaskTracker.AlertReceiver/Dockerfile \
  -t tasktracker-alert-receiver:local .
```

The Alert Receiver Dockerfile is located in its project directory; use the repository root as the build context if invoking Docker with a context path.

### Configuration

The API reads its database connection string from `ConnectionStrings:DefaultConnection` and RabbitMQ/outbox settings from application configuration. The Notifications worker reads its own connection string and RabbitMQ settings.

In Kubernetes, these values are supplied through ConfigMaps and the Secret references configured in Helm. Refer to `charts/tasktracker/values.yaml` and [`deploy/README.md`](deploy/README.md) for the exact expected Secret names and keys.

Do not copy real credentials into tracked `appsettings` files, Helm values or shell history.

### Kubernetes deployment

The main deployment procedure is intentionally documented in a separate guide because it includes Secret provisioning, persistent storage, the staged infrastructure/application installation and migration Job verification.

Start with [`deploy/README.md`](deploy/README.md), not by applying every YAML file in `k8s/` or `deploy/` indiscriminately. Some files are isolated labs, optional integrations or environment-specific examples.

## Deployment documentation

| Document | Scope |
|---|---|
| [`ARCHITECTURE.md`](ARCHITECTURE.md) | Detailed application architecture, service boundaries, persistence, messaging reliability, security and trade-offs. |
| [`deploy/README.md`](deploy/README.md) | Main Helm deployment, required Secrets, installation order, migrations, upgrades, storage and networking. |
| [`deploy/observability/README.md`](deploy/observability/README.md) | Monitoring stack installation, dashboards, exporters, logs, traces, alerting, SLI/SLOs and operational caveats. |

These guides complement this overview; they are the operational references for their respective areas.

## Current scope and limitations

TaskTracker is a learning and engineering project with production-oriented patterns, not a claim of production readiness. Important current boundaries include:

- PostgreSQL and RabbitMQ are single-instance bundled workloads in the current chart. Application replicas do not provide database or broker high availability.
- The API and Notifications logical data stores share a PostgreSQL server in the documented bundled configuration.
- Persistent volumes in the kind environment are node-local. They are not backups or a highly available storage system.
- No automated database backup and restore workflow is provided.
- Outbox records have no automated retention or archival policy.
- Dead-letter messages require operational inspection and handling.
- The Notifications worker demonstrates event processing and idempotency; external notification delivery is not implemented.
- The Alert Receiver logs webhook payloads; it is not a paging or incident-management integration.
- The current automated test project is minimal and does not provide comprehensive integration coverage.
- The Vault/External Secrets and TLS configurations require environment-specific provisioning and lifecycle management.
- Some observability settings are development-specific, and the observability guide records configuration changes that are committed but not yet verified as deployed.
- The seven-day SLO calculations require a full measurement window before they represent a complete seven-day result.

These boundaries are deliberate documentation points: distinguish a capability represented in code or manifests from a capability that has been fully operationalized in a production environment.

---

**Project focus:** practical application engineering and Kubernetes operations, with an emphasis on understanding how application code, persistence, messaging, deployment, security and observability work together.
