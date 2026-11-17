# TaskTracker — Architecture

## Overview

TaskTracker is a small microservices application deployed to Kubernetes.

It consists of two independently deployable ASP.NET Core services:

- **TaskTracker API** — owns task management and accepts HTTP requests.
- **TaskTracker Notifications** — consumes task-created events and performs notification processing.

The services communicate asynchronously through RabbitMQ. They share event contracts through a separate .NET class library.

## Architecture

```text
                       HTTP
                        |
                        v
                +----------------+
                |  TaskTracker   |
                |      API       |
                +----------------+
                   |          |
                   |          |
                   v          v
              API database   Outbox
                              |
                              v
                       Outbox Publisher
                              |
                              v
                       +------------+
                       | RabbitMQ   |
                       +------------+
                              |
                              v
                    task-created-v2
                              |
                              v
                +----------------------+
                | TaskTracker          |
                | Notifications        |
                +----------------------+
                              |
                              v
                    Notifications DB
```

## Service responsibilities

### TaskTracker API

- Exposes task CRUD endpoints.
- Owns task persistence.
- Owns the transactional outbox.
- Publishes events through the outbox background service.
- Does not make synchronous HTTP calls to Notifications.

### TaskTracker Notifications

- Consumes `TaskCreated` events from RabbitMQ.
- Owns its own PostgreSQL database and credentials.
- Stores processed task IDs for idempotency.
- Handles retries and dead-letter routing.
- Does not reference the API project.

### TaskTracker.Contracts

Contains event contracts shared by services, including `TaskCreatedNotification`.

It contains no service implementation or database access.

## Database ownership

Both services currently use the same PostgreSQL server, but they own separate logical databases and credentials.

| Service | Database | Role |
|---|---|---|
| API | tasktracker | tasktracker |
| Notifications | notifications | notifications |

This provides logical ownership and prevents Notifications from depending on the API's database schema.

The databases still share the same PostgreSQL server and therefore the same infrastructure failure domain.

## Messaging and reliability

### Transactional outbox

Task creation and its corresponding outbox record are committed in the same database transaction.

The API background publisher:

1. Reads pending outbox records.
2. Locks records using `FOR UPDATE SKIP LOCKED`.
3. Publishes persistent messages to RabbitMQ.
4. Waits for publisher confirmation.
5. Marks successfully published records as processed.

This prevents a committed task from permanently losing its corresponding event merely because RabbitMQ is temporarily unavailable.

### Delivery guarantees

The publisher provides at-least-once delivery, not exactly-once delivery.

A crash after RabbitMQ confirms a publication but before the outbox transaction commits can result in duplicate delivery.

Notifications protects against duplicate processing using a PostgreSQL unique key on `TaskId`.

### Retries and dead-lettering

Transient processing failures are retried through a dedicated retry queue with a delay.

After the configured retry limit, messages are routed to the dead-letter queue.

Malformed messages are rejected and dead-lettered.

Dead-letter messages require operational inspection and an explicit recovery or discard decision.

## Observability

The API accepts an incoming `X-Correlation-ID` header or generates one when it is absent or invalid.

The correlation ID travels through:

1. API request middleware.
2. The transactional outbox record.
3. RabbitMQ message properties.
4. Notifications consumer logging scopes.

This enables operators to search logs across both services for a particular request.

This is correlated logging, not full distributed tracing. OpenTelemetry spans and trace propagation have not been implemented.

### Kubernetes monitoring platform

The project uses a separate observability namespace for monitoring infrastructure.

The initial monitoring platform consists of:

- Metrics Server for Kubernetes resource metrics and the Metrics API.
- Prometheus for metrics collection, querying and time-series storage.
- Prometheus Operator for managing Prometheus resources.
- Grafana for dashboards and visualization.
- Alertmanager for alert management.
- kube-state-metrics for Kubernetes object-state metrics.
- Node Exporter for host-level metrics.

Metrics Server is used by Kubernetes resource-metric consumers such as
`kubectl top` and the Horizontal Pod Autoscaler. It is not the
long-term metrics database.

Prometheus independently collects metrics from Kubernetes components
and monitored applications.

The monitoring infrastructure is deployed through a separate Helm
release and does not modify the TaskTracker application release.

Prometheus, Grafana and Alertmanager use persistent storage.

The initial kind configuration disables scraping of etcd,
kube-controller-manager, kube-scheduler and kube-proxy because
their metrics endpoints are not exposed for scraping in this setup.

Metrics Server uses an insecure kubelet TLS verification workaround
for the local kind environment. This is not a production configuration.

Application-specific metrics instrumentation, centralized logging
and distributed tracing are separate implementation milestones.

## Kubernetes deployment

Each service has its own:

- Docker image.
- Kubernetes Deployment.
- Kubernetes configuration and secrets.
- Health endpoints.
- Resource requests and limits.

Notifications and the API can be deployed and scaled independently.

RabbitMQ and PostgreSQL run as separate infrastructure workloads in the `tasktracker` namespace.

Persistent storage is retained independently of application deployments.

### Workload identity and RBAC

Each application workload uses a dedicated Kubernetes ServiceAccount:

- `tasktracker-netpol-api`.
- `tasktracker-netpol-notifications`.
- `tasktracker-netpol-postgres`.
- `tasktracker-netpol-rabbitmq`.

Automatic mounting of ServiceAccount API tokens is disabled for all four application workloads. These application ServiceAccounts have no application-specific RoleBindings or ClusterRoleBindings, so they are not granted additional Kubernetes API permissions through application-level RBAC.

The External Secrets Operator operates separately, using its own ServiceAccount and the permissions required to synchronize secrets from Vault.

### Network isolation

The security lab uses Calico NetworkPolicies to enforce default-deny ingress and egress for the API, Notifications, PostgreSQL, and RabbitMQ workloads.

Explicit allow rules permit only the required communication:

- API and Notifications can reach PostgreSQL on TCP port `5432`.
- API and Notifications can reach RabbitMQ on TCP port `5672`.
- PostgreSQL and RabbitMQ accept application traffic only from the API and Notifications workloads.
- Workloads can reach cluster DNS over UDP and TCP port `53`.
- No general application ingress is permitted by these policies.

The policies are enabled in the security lab configuration. Their behavior was validated with connectivity tests covering both permitted and denied traffic.

### Secret management with Vault and External Secrets Operator

The security lab uses HashiCorp Vault with the External Secrets Operator (ESO) to manage application secrets.

Vault stores application credentials in a KV v2 secrets engine. ESO authenticates to Vault using Kubernetes authentication and a dedicated ServiceAccount. A Vault policy restricts access to the `tasktracker-netpol` application secret paths.

A Kubernetes SecretStore connects ESO to Vault. ExternalSecret resources synchronize the required values into Kubernetes Secrets consumed by the application workloads.

This keeps secret values outside Helm values files and the application repository. The application workloads continue to consume their expected Kubernetes Secret names and keys. ESO periodically refreshes the synchronized Kubernetes Secrets from Vault according to each ExternalSecret's refresh interval. Application-level credential reload behavior remains the responsibility of the consuming workloads.

### Kubernetes Secrets encryption at rest

The security lab cluster is configured to encrypt Kubernetes Secrets at rest using the API server encryption provider configuration.

The active provider is `aescbc`, using a dedicated encryption key. Existing Secrets were re-encrypted and verified to use the active key. The encryption key and configuration are stored with restricted filesystem permissions on the lab control-plane node, with backups maintained separately.

This configuration applies to the security lab cluster only. It is a cluster-level control and is not configured by the TaskTracker Helm chart.

### Container and image security

Application images are built using multi-stage Dockerfiles. The .NET SDK is used only during the build stage; the final application images use the ASP.NET Core runtime image.

The API and Notifications images are built in Release configuration and run as non-root users. Their container security settings include:

- `runAsNonRoot: true`.
- Dedicated non-root UID and GID (`10001`).
- `seccompProfile: RuntimeDefault`.
- `allowPrivilegeEscalation: false`.
- All Linux capabilities dropped.
- `readOnlyRootFilesystem: true`.

PostgreSQL and RabbitMQ also run as non-root users (UID/GID `999`), use `RuntimeDefault` seccomp, disable privilege escalation, and drop all Linux capabilities. Their root filesystems are not configured as read-only because their runtime and data paths require writable storage.

The Docker build context excludes environment files, certificate and key files, and directories named `secrets` through `.dockerignore`. These exclusions reduce accidental inclusion in build contexts; they do not replace secret management or access controls.

Images are assessed with Trivy. At the time of the Milestone 6 assessment, the API, Notifications, and RabbitMQ images had no reported HIGH or CRITICAL vulnerabilities after refresh.

The official `postgres:17` image retains upstream vulnerability findings, including findings affecting `libxml2` and `gosu`. The official image was retained rather than introducing a custom PostgreSQL image solely to address scanner findings. These residual findings must be monitored and reassessed when upstream images are refreshed.

The security settings are defined in the Helm chart templates and were verified in both rendered manifests and running Pods.

### TLS and certificate management

The TaskTracker API supports optional TLS termination directly in the ASP.NET Core Kestrel server. TLS is disabled by default in the Helm chart and can be enabled through the API TLS values.

When enabled:

- Kestrel listens on HTTP port `8080` and HTTPS port `8443`.
- The Kubernetes API Service exposes HTTPS on port `443`, targeting the container's HTTPS port.
- The API certificate and private key are provided through a Kubernetes TLS Secret.
- The Secret is mounted read-only at `/etc/tasktracker/tls` by default, with file permissions set to `0440`.
- Kestrel loads `tls.crt` and `tls.key` from the mounted Secret.
- HTTP port `8080` remains available inside the Pod for Kubernetes health probes; the API Service exposes HTTPS.

The lab deployment enables TLS using the `tasktracker-netpol-api-tls` Secret. Its certificate is signed by a dedicated lab CA and includes the Kubernetes Service DNS names as Subject Alternative Names. The CA private key is kept outside the Kubernetes cluster and repository.

The lab TLS configuration was verified by connecting to the API through a Kubernetes Service port-forward using `curl` with the lab CA certificate. Both `/health/live` and `/health/ready` returned HTTP 200, with successful certificate-chain and hostname verification.

The certificate Secret is provisioned separately from Helm. The chart references the Secret but does not create or manage its certificate lifecycle. Certificate renewal and rotation therefore require separate operational procedures.

## Health checks

Both services expose liveness and readiness endpoints.

- Liveness determines whether the application process is running.
- API readiness checks database connectivity.
- Notifications readiness indicates that its database initialization and RabbitMQ consumer startup have succeeded.

The API does not require RabbitMQ to be available to accept task creation requests. The transactional outbox allows it to continue accepting and persisting work while RabbitMQ is unavailable.

## Known trade-offs and future improvements

- Both databases share one PostgreSQL server, so they do not have independent infrastructure failure domains.
- The outbox publisher holds a database transaction and row locks while publishing to RabbitMQ.
- `SKIP LOCKED` allows multiple publishers to work concurrently, but strict global event ordering is not guaranteed.
- Outbox records currently have no automated retention or archival policy.
- Dead-letter messages require operational monitoring and handling.
- Correlation IDs provide log correlation, but OpenTelemetry distributed tracing would provide richer observability.
- The Notifications worker currently demonstrates processing and idempotency; actual external notification delivery is future application functionality.
- The shared contracts project creates a build-time dependency between services, even though they remain independently deployable.

## Architectural goal

The goal is not to eliminate all dependencies. It is to establish clear service ownership, explicit communication contracts, independent persistence boundaries, and reliable asynchronous communication.

Each service owns its behavior and data while collaborating through versionable contracts and durable messages.
