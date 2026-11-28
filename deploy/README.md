# TaskTracker Deployment Guide

This directory contains deployment configuration and operational guidance for TaskTracker.

- [Architecture overview](../ARCHITECTURE.md)
- [Observability and monitoring](observability/README.md)
- [External Secrets configuration](external-secrets/)
- [Vault Helm values](vault/values.yaml)

## 1. Deployment architecture

TaskTracker is deployed using the Helm chart in `charts/tasktracker`.

The application consists of:

- **API** — ASP.NET Core application backed by PostgreSQL.
- **Notifications** — background worker backed by PostgreSQL and RabbitMQ.
- **PostgreSQL** — persistent relational database.
- **RabbitMQ** — message broker used for asynchronous event delivery.

The chart can deploy PostgreSQL and RabbitMQ alongside the application, or be configured to use external services. However, the current NetworkPolicies are designed around the bundled, in-namespace PostgreSQL and RabbitMQ Pods. External service connectivity must be addressed before enabling those policies with external dependencies.

## 2. Prerequisites

Before deployment, ensure the target Kubernetes cluster has:

- A working Kubernetes API and sufficient capacity for the configured replicas and resource requests.
- Helm installed.
- A default StorageClass, or an explicitly configured StorageClass.
- Access to the TaskTracker container images in GHCR.
- The required Kubernetes Secrets created in the target namespace.
- A working DNS and network configuration for the application and its dependencies.

The production profile is:

```text
charts/tasktracker/values-prod.yaml
```

It configures:

| Component | Replicas | Image tag |
|---|---:|---|
| API | 3 | 2.8.0 |
| Notifications | 2 | 2.8.0 |

It also defines production resource requests and limits. PostgreSQL and RabbitMQ remain single-instance bundled services in the current chart; the replica counts above do not provide database or broker high availability.

## 3. Kubernetes Secrets

The chart references existing Kubernetes Secrets. These must exist in the release namespace before the relevant workloads start.

| Secret | Required keys | Consumers |
|---|---|---|
| `tasktracker-db-secret` | `connection-string`, `POSTGRES_DB`, `POSTGRES_USER`, `POSTGRES_PASSWORD` | API, migration Job, PostgreSQL |
| `notifications-db-secret` | `ConnectionStrings__DefaultConnection` | Notifications |
| `tasktracker-rabbitmq-secret` | `RABBITMQ_DEFAULT_USER`, `RABBITMQ_DEFAULT_PASS` | API, Notifications, RabbitMQ |

The API connection string and PostgreSQL initialization credentials are both stored in `tasktracker-db-secret`. Ensure they describe the same database, user, and password.

The Notifications connection string must point to the intended Notifications database.

Do not commit credentials to source control or put real passwords in deployment command history. Use an appropriate secret-management process to provision these Secrets.

### External Secrets and Vault

The repository includes an External Secrets integration example under `deploy/external-secrets/`.

The current `ExternalSecret` and `SecretStore` resources target the `tasktracker-netpol` namespace. Their generated Secret names also use the `tasktracker-netpol-` prefix, rather than the default names expected by the production chart.

The existing configuration demonstrates:

- Vault KV v2 access through the `secret` mount.
- HTTPS communication with the in-cluster Vault service.
- Kubernetes authentication using the `tasktracker-eso` Vault role.
- CA certificate verification using the `vault-ca` Secret.
- Synchronization of database and RabbitMQ credentials into Kubernetes Secrets.

This is an integration example for the network-policy test environment, not a ready-to-apply production configuration. A production deployment requires namespace-appropriate SecretStore and ExternalSecret resources, matching Secret names, and correctly configured Vault policies and Kubernetes authentication bindings.

Relevant files:

- `external-secrets/tasktracker-app-externalsecrets.yaml`
- `external-secrets/vault-secretstore.yaml`
- `external-secrets/vault-auth-serviceaccount.yaml`
- `external-secrets/controller-rbac.yaml`
- `external-secrets/cert-controller-rbac.yaml`
- `external-secrets/values.yaml`
- `vault/values.yaml`

## 4. Production installation

### Why installation uses two Helm operations

The API migration Job is configured as a Helm `pre-install,pre-upgrade` hook.

On a fresh installation with bundled PostgreSQL, a `pre-install` hook runs before the ordinary chart resources are created. PostgreSQL would therefore not yet be available to the migration Job.

The supported installation sequence for the bundled database and broker is consequently:

1. Install the infrastructure with API and Notifications disabled.
2. Wait for PostgreSQL and RabbitMQ to become ready.
3. Upgrade the release with API and Notifications enabled. The migration hook can now connect to PostgreSQL before the application workloads are deployed.

### Step 1 — Create the namespace and provision Secrets

Create the target namespace:

```bash
kubectl create namespace tasktracker
```

Provision the three required Secrets in that namespace using your secret-management process. Verify their names and keys without displaying their values:

```bash
kubectl get secrets -n tasktracker
```

### Step 2 — Install PostgreSQL and RabbitMQ

Install the chart with the production values while keeping the application workloads disabled:

```bash
helm upgrade --install tasktracker charts/tasktracker \
  --namespace tasktracker \
  --values charts/tasktracker/values-prod.yaml \
  --set api.enabled=false \
  --set notifications.enabled=false \
  --wait \
  --timeout 5m
```

Wait for the database and broker:

```bash
kubectl rollout status deployment/tasktracker-db \
  --namespace tasktracker \
  --timeout=180s

kubectl rollout status statefulset/tasktracker-rabbitmq \
  --namespace tasktracker \
  --timeout=180s
```

### Step 3 — Deploy the application

Upgrade the existing release with API and Notifications enabled:

```bash
helm upgrade --install tasktracker charts/tasktracker \
  --namespace tasktracker \
  --values charts/tasktracker/values-prod.yaml \
  --wait \
  --timeout 5m
```

During this upgrade, Helm runs the API migration Job before updating the ordinary application resources.

### Step 4 — Verify the migration Job

The Job is named `tasktracker-api-migrations`:

```bash
kubectl wait \
  --for=condition=complete \
  job/tasktracker-api-migrations \
  --namespace tasktracker \
  --timeout=180s
```

Inspect its status and logs:

```bash
kubectl describe job tasktracker-api-migrations \
  --namespace tasktracker

kubectl logs job/tasktracker-api-migrations \
  --namespace tasktracker
```

Successful execution prints:

```text
Database migrations completed successfully.
```

The Job uses the API image and invokes it with `--migrate`. EF Core applies pending migrations from the source-controlled migration set. Normal API startup does not perform database migrations.

The successful Job is retained for inspection and is deleted before a subsequent hook execution.

### Step 5 — Verify application workloads

Check the Deployments and Pods:

```bash
kubectl get deployments,pods -n tasktracker
```

Check the Services and persistent volume claims:

```bash
kubectl get services,pvc -n tasktracker
```

Check Helm release status:

```bash
helm status tasktracker --namespace tasktracker
```

## 5. Image versioning and upgrades

The production values use versioned GHCR images:

```text
ghcr.io/ardalankhazraei/tasktracker-api:2.8.0
ghcr.io/ardalankhazraei/tasktracker-notifications:2.8.0
```

For a release upgrade:

1. Publish and verify the intended API and Notifications images.
2. Update the image tags in `values-prod.yaml`.
3. Ensure PostgreSQL is available and the required Secrets exist.
4. Run `helm upgrade` using the production values.
5. Verify the migration Job and application rollouts.

Avoid using mutable image tags such as `latest` for production deployments.

The migration hook runs on Helm install and upgrade. If there are no pending migrations, EF Core checks the migration history and does not reapply migrations that have already been applied.

## 6. Storage and data protection

The production values leave `storageClassName` and `volumeName` empty for PostgreSQL and RabbitMQ. This allows Kubernetes to use the cluster's default StorageClass and dynamically provision volumes where supported.

Verify the cluster's default StorageClass before deployment:

```bash
kubectl get storageclass
```

The current bundled PostgreSQL and RabbitMQ configurations are single-instance deployments. Persistent volumes protect against some Pod restarts and rescheduling scenarios, but they are not backups and do not provide high availability.

Production operation should include:

- Automated database backups stored outside the cluster.
- Regular restore tests.
- A documented retention policy.
- Monitoring of PVC capacity and storage health.
- A deliberate recovery procedure for database and broker failures.

For higher availability, consider managed database and broker services or appropriately designed clustered deployments. A multi-node RabbitMQ deployment requires additional clustering, discovery, replication, and failure-domain configuration; simply increasing its replica count is insufficient.

## 7. Networking and external dependencies

The chart's NetworkPolicies are designed around the bundled PostgreSQL and RabbitMQ Pods.

When NetworkPolicies are enabled, application egress rules permit traffic to the bundled services and DNS. They do not currently provide general egress rules for arbitrary external database or broker endpoints.

Consequently, using external PostgreSQL or RabbitMQ requires appropriate NetworkPolicy changes and connectivity validation before deployment.

For an external PostgreSQL deployment, the database must already be reachable before the migration hook executes. The required database Secret must also exist before the Helm operation.

## 8. TLS

The chart supports optional API TLS configuration. TLS requires a separately provisioned Kubernetes TLS Secret and matching chart values.

The production values file does not enable API TLS by default. Configure and validate certificate provisioning, renewal, and rotation as part of the production ingress and transport-security design.

## 9. Observability

For Prometheus, Grafana, metrics, dashboards, and alerting instructions, see:

[Observability deployment and operations](observability/README.md)

Keep observability installation and maintenance procedures in that dedicated guide.

## 10. CI deployment validation

The GitHub Actions workflow validates deployment behavior in an ephemeral Kubernetes kind cluster.

The workflow:

- Creates temporary application configuration and Secrets.
- Deploys PostgreSQL and RabbitMQ before enabling the application.
- Runs and verifies the migration Job.
- Exercises application deployment and smoke tests.
- Validates Helm rollback behavior.

These tests do not deploy to or modify a developer's local Kubernetes cluster. They provide repeatable validation in a disposable CI environment.

For implementation details, see `.github/workflows/ci.yml` and the [architecture documentation](../ARCHITECTURE.md).
