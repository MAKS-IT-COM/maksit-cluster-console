# What's new

Short notes shown in the app after an upgrade. The full history, including maintainer notes, is [CHANGELOG.md](CHANGELOG.md).

## [Unreleased]

## [0.9.11] - 2026-12-13

- Overview and chat call out a Longhorn volume held on the wrong node by a leftover `longhorn-ui` ticket while CSI needs another node. **Release for CSI** clears those UI/API tickets and leaves CSI alone. Volume Node tips list attachment tickets.

## [0.9.10] - 2026-03-09

- Settings -> AI can point Chat at MaksIT Ollama Proxy: set Endpoint to the proxy URL and Proxy group to the workload group (sent as X-MaksIT-Proxy-Group). Leave Proxy group empty to keep using local Ollama.

## [0.9.3] - 2026-11-03

- The mouse pointer is hidden while the bubbles screen saver is showing.

## [0.9.2] - 2026-11-02

- View -> Full screen or F11 fills the display. Escape leaves full screen.
- Settings -> Screen saver can show translucent bubbles after idle while full screen, so the console stays visible on a wall display.

## [0.9.1] - 2026-10-31

- The cluster catalog can collapse to a Connections rail, the same way the details pane collapses. The choice is kept.
- Overview charts show usage sooner. Leaving a watched table open no longer lists every pod every few seconds.
- The Linux Flatpak no longer ships kubelogin. Download CLI installs it into the app with the other cloud CLIs.

## [0.9.0] - 2026-10-21

- S3 Browser, under Longhorn, opens the default backup target and any other S3 targets. It lists every bucket those credentials can see, and opens, uploads, downloads, and edits objects.
- Longhorn volumes use the same columns as the Longhorn UI. Attach, Detach, schedule a backup, list backups, and run recurring jobs from that page.
- Overview and chat call out a leftover attached Longhorn volume beside a new volume for the same claim. Detach the leftover, then attach the new one.
- Cloud adds Google Kubernetes Engine, Azure Kubernetes Service, Amazon EKS, Oracle Kubernetes, DigitalOcean Kubernetes, or IBM Cloud Kubernetes by running that provider's CLI. On Linux, Download CLI installs the CLI into the app.
- A System Backup job shows Volume backup policy: If not present, Always, or Disabled.
- A truncated settings.json no longer crashes the app. The unreadable file is kept beside it, and the app continues.

## [0.8.9] - 2026-10-09

- When AI is on, Chat sits on the cluster overview. Analyze issues explains the current warnings and errors.
- The details pane, and the overview chat, can collapse to a rail and open again. The choice is kept.
- A ControllerRevision opens in the details pane. Its data values are shown as text.
- Help → About, What's New, and Logs open in the shared windows. A crash still shows the details and keeps a copy under Help → Logs.

## [0.8.8] - 2026-10-06

- A ControllerRevision opens in the details pane. Its data values are shown as text.

## [0.8.7] - 2026-10-05

- When AI is on, Chat sits on the cluster overview. Analyze issues explains the current warnings and errors.
- The details pane, and the overview chat, can collapse to a rail and open again. The choice is kept.

## [0.8.6] - 2026-10-03

- The drain dialog can show a short AI note on whether it is safe to continue, which pods will move, and which stay.
- Cordon and Drain stay hidden unless another Ready node can take pods.
- A resource list that the API answers with Too Many Requests, including while storage is still initializing, is retried. If it still fails, the message says the cluster is still preparing that list.

## [0.8.5] - 2026-10-01

- Helm Charts lists each chart version installed in the cluster, from the release secrets, instead of an empty page.
- Helm releases show revision history, user-supplied values, the rendered manifest, and a diff between two revisions.
- Drain asks before it changes the node. The dialog is a table: teal Will move, amber Will remain, including anything a PodDisruptionBudget would refuse. Long text wraps and the row grows. Drain continues only after you accept. Cancel leaves the node as it is. A denied eviction is not deleted.
- Longhorn volumes and nodes, and CloudNativePG clusters, appear in the navigator when those APIs are installed.
- Cluster issues include LoadBalancer services that are pending or unreachable, and PersistentVolumeClaims that are Pending.
- Hint explains the kind on screen.

## [0.8.3] - 2026-09-29

- Pod Terminal opens a live shell. Attach follows a container's output. Debug adds an ephemeral container.
- Deployments, StatefulSets, and DaemonSets can pause, resume, show rollout history, and undo.
- PersistentVolumeClaims can be resized. Storage classes and volumes can switch reclaim policy between Delete and Retain. A class change is delete-and-recreate; the dialog explains the gap for new claims.
- Certificate signing requests can be approved or denied. A ServiceAccount token is created and shown once.
- Node details include an Images tab. Cached images are marked Used or Unused from the pods on that node.
- The navigator adds admission policies, CSI objects, API services, flow schemas, priority levels, and dynamic resource allocation types. Custom resource tables use the CRD additional printer columns.
- A list can send a label selector with the API request.
- YAML apply falls back to create or replace when the API server rejects an apply patch.
- Settings → AI sets the local Ollama endpoint and model. Chat stays read-only unless the agent is enabled; restart, pod delete, scale, and apply then wait for a confirmation.
- Help → About shows the product, license, and contact.
- YAML highlighting covers the whole document.

## [0.8.1] - 2026-09-27

- Windows setup keeps a single desktop shortcut across upgrades.

## [0.8.0] - 2026-09-26

- Help → Logs shows the app log and crash reports, and an unhandled error opens a copyable debug window instead of closing the app.
- YAML view, volume files, and ConfigMap/Secret values highlight as JSON or YAML.
- Services table includes Status: Active, Pending, or Unreachable.
- Applying YAML for a LoadBalancer service no longer crashes when the last-applied annotation contains a newline.

## [0.6.0] - 2026-08-30

- Footer actions that can run independently apply to every selected table row, not only the current row.

## [0.5.0] - 2026-08-22

- Applications shows live CPU and memory when metrics-server is available.
- Deployments, StatefulSets, and DaemonSets include CPU and memory columns.

## [0.4.2] - 2026-08-21

- Switching kubectl current-context no longer writes extra kubeconfig backup files.
- ConfigMap and Secret editors accept multiline values.

## [0.4.1] - 2026-08-21

- Staying on a resource table picks up cluster changes on the automatic refresh.
- Logs Follow tails new pod lines, and turning Follow off no longer mixes the live stream into the log text.

## [0.4.0] - 2026-08-20

- Resource table filters, sort, column widths, and search are kept per cluster.

## [0.3.0] - 2026-08-20

- The catalog radio sets kubectl current-context. The asterisk marker and Use for kubectl button are gone.

## [0.2.1] - 2026-08-20

- Resource table IP columns sort as addresses.

## [0.2.0] - 2026-08-20

- Port-forwards are listed under Network → Port Forwarding, can be restored after a reconnect, and open in the browser on double-click.
- Local and Remote labels make the two port fields explicit.
- Resource table footer and edit bars show only for a selected row that can use them.

## [0.1.0] - 2026-08-19

- First public release of MaksIT Cluster Console: catalog, navigator, tables, YAML apply, logs, exec, port-forward, Helm, Dapr, and a read-only local Ollama Chat tab.
