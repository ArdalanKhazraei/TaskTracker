
{{/*
Return the application base name.
*/}}
{{- define "tasktracker.fullname" -}}
{{- if .Values.fullnameOverride -}}
{{- .Values.fullnameOverride | trunc 63 | trimSuffix "-" -}}
{{- else -}}
{{- .Release.Name | trunc 63 | trimSuffix "-" -}}
{{- end -}}
{{- end }}

{{/*
Common labels.
*/}}
{{- define "tasktracker.labels" -}}
helm.sh/chart: {{ .Chart.Name }}-{{ .Chart.Version | replace "+" "_" }}
app.kubernetes.io/name: {{ .Chart.Name }}
app.kubernetes.io/instance: {{ .Release.Name }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
{{- end }}

{{/*
API selector label.
*/}}
{{- define "tasktracker.apiSelectorLabels" -}}
app: {{ include "tasktracker.fullname" . }}-api
{{- end }}

{{/*
Notifications selector label.
*/}}
{{- define "tasktracker.notificationsSelectorLabels" -}}
app: {{ include "tasktracker.fullname" . }}-notifications
{{- end }}
