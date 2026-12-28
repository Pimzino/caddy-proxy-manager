import { useState, type FormEvent } from 'react';
import { Link } from 'react-router';
import {
  ArrowUpCircle,
  Download,
  ExternalLink,
  MoreHorizontal,
  Play,
  RotateCw,
  Server,
  Square,
  Undo2,
  Upload,
  Wrench,
} from 'lucide-react';
import { ApiError, errorMessage } from '@/api/client';
import {
  useBinaryOverview,
  useCaddyAction,
  useCaddyStatus,
  useInstallBinary,
  useRollbackBinary,
  useUploadBinary,
  useUpstreams,
} from '@/api/hooks';
import type { CaddyStatus } from '@/api/types';
import { useAuth } from '@/auth';
import { useFeedback } from '@/components/feedback';
import { JobDialog } from '@/components/JobDialog';
import { ManagerUpdateCallout } from '@/components/ManagerUpdateCallout';
import { caddyStateInfo } from '@/components/layout/CaddyStatusPill';
import { useOpenManagerUpdate } from '@/components/ManagerUpdateDialog';
import { ReleaseNotes } from '@/components/ReleaseNotes';
import {
  Badge,
  Button,
  Callout,
  Card,
  CardBody,
  CardHeader,
  Chip,
  DescriptionList,
  Dialog,
  DropdownMenu,
  EmptyState,
  Field,
  FileInput,
  LoadingBlock,
  PageHeader,
  StatusDot,
  Table,
  TBody,
  TD,
  TH,
  THead,
  Textarea,
  TR,
  useConfirm,
  useToast,
} from '@/components/ui';
import { formatDateTime, formatNumber, formatRelative } from '@/lib/format';
import { pluginsOutsideBuild } from '@/lib/plugins';
import { useNow } from '@/lib/useNow';

export default function ServicePage() {
  const status = useCaddyStatus();
  const binary = useBinaryOverview();
  const [jobId, setJobId] = useState<string | null>(null);
  const [uploadDialog, setUploadDialog] = useState(false);

  return (
    <>
      <PageHeader title="Service & Updates" description="Control the Caddy service and the Caddy version it runs." />
      <ManagerUpdateCallout className="mb-4" />
      <div className="grid grid-cols-1 gap-4 xl:grid-cols-2">
        <ServiceCard status={status.data} error={status.error} loading={status.isPending} />
        <BinaryCard onJob={setJobId} onUpload={() => setUploadDialog(true)} />
      </div>
      {(binary.data?.pinned.notes || binary.data?.pinned.notesHtml) && (
        <Card className="mt-4">
          <CardHeader
            title={`Release notes — ${binary.data.pinned.version}`}
            description={binary.data.pinned.publishedAt ? `Published ${formatDateTime(binary.data.pinned.publishedAt)}` : undefined}
            actions={
              binary.data.pinned.url && (
                <a
                  href={binary.data.pinned.url}
                  target="_blank"
                  rel="noopener noreferrer"
                  className="inline-flex items-center gap-1 text-sm text-accent-text hover:underline"
                >
                  View on GitHub <ExternalLink size={12} aria-hidden />
                </a>
              )
            }
          />
          <CardBody className="max-h-[420px] overflow-y-auto text-sm text-fg-muted">
            <ReleaseNotes release={binary.data.pinned} />
          </CardBody>
        </Card>
      )}
      <UpstreamsCard />
      <JobDialog jobId={jobId} onClose={() => setJobId(null)} />
      {uploadDialog && <UploadBinaryDialog pinned={binary.data?.pinned.version} onClose={() => setUploadDialog(false)} onJob={setJobId} />}
    </>
  );
}

function ServiceCard({ status, error, loading }: { status?: CaddyStatus; error: unknown; loading: boolean }) {
  const { canOperate, isAdmin } = useAuth();
  const action = useCaddyAction();
  const confirm = useConfirm();
  const toast = useToast();
  const feedback = useFeedback();
  const now = useNow(30_000);
  const info = caddyStateInfo(status);
  const running = status?.state === 'running';
  const isService = status?.hostMode === 'windows-service';

  const run = async (a: Parameters<typeof action.mutate>[0], label: string) => {
    if (a === 'stop') {
      const ok = await confirm({
        title: 'Stop Caddy?',
        message: 'All sites, redirects and streams served by this server go offline until Caddy is started again.',
        confirmLabel: 'Stop Caddy',
        danger: true,
      });
      if (!ok) return;
    }
    if (a === 'service/uninstall') {
      const ok = await confirm({
        title: 'Uninstall the Caddy service?',
        message: 'Caddy is stopped and its Windows service registration removed. The binary and configuration are kept.',
        confirmLabel: 'Uninstall service',
        danger: true,
      });
      if (!ok) return;
    }
    action.mutate(a, {
      onSuccess: (s) => {
        if (s.lastError) toast.warning(`${label}: completed with a warning`, s.lastError);
        else toast.success(label);
      },
      onError: (err) => feedback.failed(err, { title: `${label} failed` }),
    });
  };

  return (
    <Card>
      <CardHeader
        icon={<Server size={16} />}
        title="Caddy service"
        description={isService ? 'Windows service “Caddy” (LocalSystem)' : status ? 'Child process of the manager (development mode)' : undefined}
        actions={
          canOperate &&
          status?.binaryInstalled && (
            <>
              {running ? (
                <Button size="sm" icon={<Square size={14} />} onClick={() => void run('stop', 'Caddy stopped')} loading={action.isPending && action.variables === 'stop'}>
                  Stop
                </Button>
              ) : (
                <Button
                  size="sm"
                  variant="primary"
                  icon={<Play size={14} />}
                  onClick={() => void run('start', 'Caddy started')}
                  loading={action.isPending && action.variables === 'start'}
                  disabled={isService && !status.serviceInstalled}
                >
                  Start
                </Button>
              )}
              <Button size="sm" icon={<RotateCw size={14} />} onClick={() => void run('restart', 'Caddy restarted')} loading={action.isPending && action.variables === 'restart'}>
                Restart
              </Button>
              {isAdmin && isService && (
                <DropdownMenu
                  width={220}
                  items={[
                    {
                      label: status.serviceInstalled ? 'Repair service' : 'Install service',
                      icon: <Wrench size={14} />,
                      onSelect: () => void run('service/install', status.serviceInstalled ? 'Service repaired' : 'Service installed'),
                    },
                    {
                      label: 'Uninstall service',
                      icon: <Square size={14} />,
                      danger: true,
                      hidden: !status.serviceInstalled,
                      onSelect: () => void run('service/uninstall', 'Service uninstalled'),
                    },
                  ]}
                  trigger={(p) => <Button {...p} size="sm" variant="ghost" iconOnly aria-label="More service actions" icon={<MoreHorizontal size={16} />} />}
                />
              )}
            </>
          )
        }
      />
      <CardBody>
        {loading ? (
          <LoadingBlock />
        ) : error ? (
          <Callout tone="danger" title="Could not read the Caddy status">
            {errorMessage(error)}
          </Callout>
        ) : status ? (
          <div className="flex flex-col gap-4">
            {!status.binaryInstalled && (
              <Callout tone="warning" title="Caddy is not installed">
                Install the Caddy binary from the panel on the right. The manager downloads the version it was tested with and verifies its checksum.
              </Callout>
            )}
            {status.binaryInstalled && isService && !status.serviceInstalled && (
              <Callout
                tone="warning"
                title="The Caddy service is not registered"
                actions={
                  isAdmin && (
                    <Button size="sm" onClick={() => void run('service/install', 'Service installed')}>
                      Install service
                    </Button>
                  )
                }
              >
                Caddy must run as a Windows service so it starts with the server.
              </Callout>
            )}
            {status.lastError && (
              <Callout tone="danger" title="Last error">
                <span className="mono text-xs break-words">{status.lastError}</span>
              </Callout>
            )}
            <DescriptionList
              items={[
                { label: 'State', value: <StatusDot tone={info.tone} label={info.label} pulse={info.pulse} /> },
                {
                  label: 'Admin API',
                  value: status.adminReachable ? (
                    <StatusDot tone="success" label="Reachable" />
                  ) : (
                    <StatusDot tone={running ? 'danger' : 'neutral'} label="Unreachable" />
                  ),
                },
                { label: 'Version', value: status.version ?? '—', mono: true },
                {
                  label: 'Running since',
                  value: status.startedAt ? `${formatDateTime(status.startedAt)} (${formatRelative(status.startedAt, now)})` : '—',
                  hidden: !running,
                },
                { label: 'Process ID', value: status.processId ?? '—', mono: true, hidden: !status.processId },
                { label: 'Host mode', value: isService ? 'Windows service' : 'Process (development)' },
                { label: 'Start type', value: status.serviceStartType ?? '—', hidden: !isService },
                { label: 'Binary', value: status.binaryPath || '—', mono: true },
                { label: 'Config file', value: status.configPath || '—', mono: true },
              ]}
            />
          </div>
        ) : null}
      </CardBody>
    </Card>
  );
}

function BinaryCard({ onJob, onUpload }: { onJob: (id: string) => void; onUpload: () => void }) {
  const openManagerUpdate = useOpenManagerUpdate();
  const { isAdmin } = useAuth();
  const binary = useBinaryOverview();
  const install = useInstallBinary();
  const rollback = useRollbackBinary();
  const feedback = useFeedback();
  const confirm = useConfirm();
  const o = binary.data;
  const pinned = o?.pinned.version ?? '';
  // Installed, not the supported version, and not older than it.
  const newer = !!o?.versionMismatch && !o.updateAvailable;
  const needUpload = pluginsOutsideBuild(o, o?.desiredPlugins ?? []);
  // The manager can only install what it was tested with: the official release, or the published build with plugins.
  const blocked = !o
    ? null
    : needUpload.length > 0
      ? 'upload'
      : o.desiredPlugins.length > 0 && !o.pluginBuildAvailable
        ? 'noBuild'
        : null;

  const startInstall = async () => {
    if (!o) return;
    const verb = !o.installed ? 'Install' : o.updateAvailable ? 'Update' : newer ? 'Replace' : 'Reinstall';
    const ok = await confirm({
      title: !o.installed ? `Install Caddy ${pinned}?` : o.updateAvailable ? `Update Caddy to ${pinned}?` : newer ? `Replace Caddy ${o.installed.version} with ${pinned}?` : `Reinstall Caddy ${pinned}?`,
      message: (
        <>
          Caddy {pinned} is downloaded{o.desiredPlugins.length ? ' (the tested build with plugins)' : ' (the official release)'}, its checksum is verified and
          the current configuration is validated against it.
          {o.installed && ' Caddy is then restarted — expect a few seconds of downtime. If it fails to start, the previous version is restored automatically.'}
        </>
      ),
      confirmLabel: verb,
    });
    if (!ok) return;
    install.mutate(undefined, {
      onSuccess: (job) => onJob(job.id),
      onError: (err) => feedback.failed(err, { title: `${verb} failed to start` }),
    });
  };

  const startRollback = async () => {
    if (!o?.canRollback) return;
    const target = o.previousVersion ?? 'the previous version';
    const ok = await confirm({
      title: `Roll back Caddy to ${target}?`,
      message: (
        <>
          The previous binary is validated against the current configuration and swapped in; Caddy is restarted (a few seconds of downtime).
          The current version{o.installed ? ` (${o.installed.version})` : ''} becomes the new rollback target. Plugins in the previous binary
          may differ from your desired plugin list.
        </>
      ),
      confirmLabel: 'Roll back',
      danger: true,
    });
    if (!ok) return;
    rollback.mutate(undefined, {
      onSuccess: (job) => onJob(job.id),
      onError: (err) => feedback.failed(err, { title: 'Rollback failed to start' }),
    });
  };

  return (
    <Card>
      <CardHeader
        icon={<ArrowUpCircle size={16} />}
        title="Caddy binary"
        description={o?.platform ? `Platform ${o.platform}` : undefined}
        actions={
          <>
            {isAdmin && o && (
              <DropdownMenu
                width={250}
                items={[
                  { label: 'Upload binary (offline)…', icon: <Upload size={14} />, onSelect: onUpload },
                  {
                    label: `Roll back to ${o.previousVersion ?? 'previous version'}`,
                    icon: <Undo2 size={14} />,
                    onSelect: () => void startRollback(),
                    hidden: !o.canRollback,
                  },
                ]}
                trigger={(p) => <Button {...p} size="sm" variant="ghost" iconOnly aria-label="More binary actions" icon={<MoreHorizontal size={16} />} />}
              />
            )}
          </>
        }
      />
      <CardBody>
        {binary.isPending ? (
          <LoadingBlock />
        ) : binary.isError ? (
          <Callout tone="danger" title="Could not read binary information">
            {errorMessage(binary.error)}
          </Callout>
        ) : o ? (
          <div className="flex flex-col gap-4">
            {blocked && (!o.installed || o.versionMismatch || o.pluginsOutOfSync) ? (
              <Callout
                tone="warning"
                title={blocked === 'upload' ? 'Your plugins need a Caddy you build yourself' : 'No tested build with plugins for this manager version'}
                actions={
                  isAdmin && (
                    <Button size="sm" icon={<Upload size={14} />} onClick={onUpload}>
                      Upload binary…
                    </Button>
                  )
                }
              >
                {blocked === 'upload' ? (
                  <>
                    The tested build does not contain <span className="mono break-all">{needUpload.join(', ')}</span>. Build Caddy {pinned} with your plugins
                    and upload it, or remove {needUpload.length === 1 ? 'the plugin' : 'these plugins'} on the{' '}
                    <Link to="/caddy/plugins" className="text-accent-text hover:underline">
                      Plugins page
                    </Link>
                    .{o.installed && ' Until then, the installed Caddy is left as it is.'}
                  </>
                ) : (
                  <>
                    This version of Caddy Proxy Manager was published without a Caddy build that contains plugins. Build Caddy {pinned} with your plugins and
                    upload it.
                  </>
                )}
              </Callout>
            ) : !o.installed ? (
              <Callout
                tone="warning"
                title="No Caddy binary installed"
                actions={
                  isAdmin && (
                    <Button size="sm" variant="primary" onClick={() => void startInstall()} loading={install.isPending}>
                      Install Caddy {pinned}
                    </Button>
                  )
                }
              >
                The manager downloads the Caddy version it was tested with from GitHub and verifies its checksum.
              </Callout>
            ) : (
              o.versionMismatch && (
                <Callout
                  tone={newer ? 'warning' : 'info'}
                  title={newer ? `Caddy ${o.installed.version} is not tested with this manager` : `Caddy ${pinned} is the supported version`}
                  actions={
                    isAdmin && (
                      <Button size="sm" variant="primary" onClick={() => void startInstall()} loading={install.isPending}>
                        {newer ? `Install supported version ${pinned}` : `Update to ${pinned}`}
                      </Button>
                    )
                  }
                >
                  {newer ? (
                    <>
                      This version of Caddy Proxy Manager supports <span className="mono">{pinned}</span>. A newer Caddy can behave differently or reject
                      the generated configuration.
                    </>
                  ) : (
                    <>
                      Installed: <span className="mono">{o.installed.version}</span>. This version of Caddy Proxy Manager is tested with{' '}
                      <span className="mono">{pinned}</span>. Review the release notes below before updating.
                    </>
                  )}
                </Callout>
              )
            )}
            {o.pluginsOutOfSync && !blocked && (
              <Callout
                tone="warning"
                title="Plugins out of sync"
                actions={
                  <Link to="/caddy/plugins" className="text-sm font-medium text-accent-text hover:underline">
                    Review
                  </Link>
                }
              >
                The installed Caddy does not match the desired plugins. Install the matching build to apply them.
              </Callout>
            )}
            <DescriptionList
              items={[
                {
                  label: 'Installed',
                  value: o.installed ? (
                    <span className="flex flex-wrap items-center gap-2">
                      <span className="mono">{o.installed.version}</span>
                      {o.updateAvailable ? (
                        <Badge tone="info">Update available</Badge>
                      ) : newer ? (
                        <Badge tone="warning">Untested version</Badge>
                      ) : (
                        <Badge tone="success">Supported</Badge>
                      )}
                    </span>
                  ) : (
                    'Not installed'
                  ),
                },
                { label: 'Installed on', value: formatDateTime(o.installed?.installedAt), hidden: !o.installed?.installedAt },
                {
                  label: 'Supported version',
                  value: (
                    <span>
                      <span className="mono">{pinned}</span>
                      <span className="text-fg-subtle"> · set by the Caddy Proxy Manager version</span>
                    </span>
                  ),
                },
                {
                  label: 'Plugins',
                  value:
                    o.installed && o.installed.plugins.length > 0 ? (
                      <span className="flex flex-wrap gap-1">
                        {o.installed.plugins.map((p) => (
                          <Chip key={p}>{p}</Chip>
                        ))}
                      </span>
                    ) : (
                      <span className="text-fg-subtle">Standard build</span>
                    ),
                },
                { label: 'Binary path', value: o.installed?.path ?? '—', mono: true, hidden: !o.installed },
                {
                  label: 'Previous version',
                  value: (
                    <span className="flex flex-wrap items-center gap-2">
                      <span className="mono">{o.previousVersion ?? 'unknown'}</span>
                      {isAdmin && (
                        <Button size="xs" icon={<Undo2 size={12} />} onClick={() => void startRollback()} loading={rollback.isPending}>
                          Roll back
                        </Button>
                      )}
                    </span>
                  ),
                  hidden: !o.canRollback,
                },
                {
                  label: 'Manager version',
                  value: (
                    <span className="flex flex-wrap items-center gap-2">
                      <span className="mono">v{(o.managerVersion ?? '').replace(/^v/, '')}</span>
                      {o.managerUpdateAvailable && o.managerLatestVersion && (
                        <button type="button" onClick={openManagerUpdate} className="text-sm text-accent-text hover:underline">
                          v{o.managerLatestVersion.replace(/^v/, '')} available — what’s new
                        </button>
                      )}
                    </span>
                  ),
                  hidden: !o.managerVersion,
                },
              ]}
            />
            {isAdmin && o.installed && !o.versionMismatch && !blocked && (
              <div>
                <Button size="sm" icon={<Download size={14} />} onClick={() => void startInstall()} loading={install.isPending}>
                  Reinstall {pinned}
                </Button>
              </div>
            )}
          </div>
        ) : null}
      </CardBody>
    </Card>
  );
}

const SHA512_RE = /^[0-9a-f]{128}$/i;
const BINARY_NAME_RE = /\.(exe|zip|tar\.gz)$/i;

/** Offline / air-gapped install: upload caddy.exe or an official release archive; runs the same verified swap as an update. */
function UploadBinaryDialog({ pinned, onClose, onJob }: { pinned?: string; onClose: () => void; onJob: (id: string) => void }) {
  const [file, setFile] = useState<File | null>(null);
  const [sha512, setSha512] = useState('');
  const [errors, setErrors] = useState<{ file?: string; sha512?: string; general?: string }>({});
  const upload = useUploadBinary();
  const feedback = useFeedback();

  const submit = (e: FormEvent) => {
    e.preventDefault();
    const hash = sha512.replace(/\s+/g, '').toLowerCase();
    const next: typeof errors = {};
    if (!file) next.file = 'Choose caddy.exe or a release archive.';
    else if (!BINARY_NAME_RE.test(file.name)) next.file = 'Upload caddy.exe, a .zip or a .tar.gz release archive.';
    if (hash && !SHA512_RE.test(hash)) next.sha512 = 'A SHA-512 checksum is 128 hexadecimal characters.';
    setErrors(next);
    if (Object.keys(next).length || !file) return;
    upload.mutate(
      { file, sha512: hash || undefined },
      {
        onSuccess: (job) => {
          onClose();
          onJob(job.id);
        },
        onError: (err) => {
          if (err instanceof ApiError && (err.status === 400 || err.status === 409 || err.status === 413)) {
            const fe = err.errors ?? {};
            setErrors({
              file: fe.file?.join(' ') ?? fe.File?.join(' '),
              sha512: fe.sha512?.join(' ') ?? fe.Sha512?.join(' '),
              general: fe.file || fe.File || fe.sha512 || fe.Sha512 ? undefined : err.status === 413 ? 'The file is larger than the server accepts.' : err.display,
            });
            return;
          }
          feedback.failed(err, { title: 'Upload failed' });
        },
      },
    );
  };

  return (
    <Dialog
      open
      onClose={onClose}
      dismissible={!upload.isPending}
      title="Upload a Caddy binary"
      description="For servers without Internet access and for a Caddy you built with other plugins. The file goes through the same checks as an online update: version check, validation of the current configuration, swap with automatic rollback."
      footer={
        <>
          <Button onClick={onClose} disabled={upload.isPending}>
            Cancel
          </Button>
          <Button type="submit" form="upload-binary" variant="primary" icon={<Upload size={14} />} loading={upload.isPending}>
            {upload.isPending ? 'Uploading…' : 'Upload and install'}
          </Button>
        </>
      }
    >
      <form id="upload-binary" onSubmit={submit} noValidate className="flex flex-col gap-4">
        {errors.general && <Callout tone="danger">{errors.general}</Callout>}
        {pinned && (
          <Callout tone="warning" title={`Use Caddy ${pinned}`}>
            This version of Caddy Proxy Manager is tested with <span className="mono">{pinned}</span> only. Any other version is untested: it can reject the
            configuration or behave differently. Use one only in an emergency, for example for an urgent security fix.
          </Callout>
        )}
        <Field
          label="Binary or release archive"
          required
          error={errors.file}
          hint={
            <>
              <span className="mono">caddy.exe</span> (for example one you built with your plugins), the official archive{' '}
              <span className="mono">caddy_{pinned?.replace(/^v/, '') ?? '<version>'}_windows_amd64.zip</span>, or{' '}
              <span className="mono">caddy-with-plugins_…_windows_amd64.zip</span> from this manager version’s GitHub release.
            </>
          }
        >
          <FileInput
            accept=".exe,.zip,.gz,application/zip,application/x-msdownload,application/gzip"
            onFile={(f) => {
              setFile(f);
              setErrors((x) => ({ ...x, file: undefined, general: undefined }));
            }}
          />
        </Field>
        <Field
          label="SHA-512 checksum"
          error={errors.sha512}
          hint="Optional but recommended: the value for your file from caddy_<version>_checksums.txt, or Get-FileHash -Algorithm SHA512. The upload is rejected if it does not match."
        >
          <Textarea
            mono
            rows={3}
            spellCheck={false}
            autoComplete="off"
            placeholder="e.g. 3f1a9c0d…"
            value={sha512}
            onChange={(e) => {
              setSha512(e.target.value);
              setErrors((x) => ({ ...x, sha512: undefined }));
            }}
          />
        </Field>
      </form>
    </Dialog>
  );
}

function UpstreamsCard() {
  const ups = useUpstreams();
  if (ups.isError || (ups.data && ups.data.length === 0)) {
    return (
      <Card className="mt-4">
        <CardHeader title="Upstream health" description="Live state of reverse-proxy backends reported by Caddy. Health is known only where a check measures it: the host’s active health check, or passive checks on hosts with several upstreams." />
        <EmptyState
          title={ups.isError ? 'Upstream data unavailable' : 'No upstreams reported'}
          description={ups.isError ? 'Caddy’s admin API is not reachable.' : 'Caddy reports upstreams once proxy hosts receive traffic.'}
        />
      </Card>
    );
  }
  return (
    <Card className="mt-4">
      <CardHeader title="Upstream health" description="Live state of reverse-proxy backends reported by Caddy. Health is known only where a check measures it: the host’s active health check, or passive checks on hosts with several upstreams." />
      {ups.isPending ? (
        <LoadingBlock />
      ) : (
        <Table>
          <THead>
            <tr>
              <TH>Address</TH>
              <TH>Health</TH>
              <TH className="text-right">Active requests</TH>
              <TH className="text-right">Recent failures</TH>
            </tr>
          </THead>
          <TBody>
            {(ups.data ?? []).map((u) => (
              <TR key={u.address}>
                <TD className="mono">{u.address}</TD>
                <TD>
                  {u.monitored === false ? (
                    <span title="No health check measures this upstream (enable the active health check on its host). Caddy would report it healthy even when it is down.">
                      <StatusDot tone="neutral" label="Not monitored" />
                    </span>
                  ) : u.healthy ? (
                    <StatusDot tone="success" label="Healthy" />
                  ) : (
                    <StatusDot tone="danger" label="Unhealthy" />
                  )}
                </TD>
                <TD className="mono text-right">{formatNumber(u.numRequests)}</TD>
                <TD className="mono text-right">{formatNumber(u.fails)}</TD>
              </TR>
            ))}
          </TBody>
        </Table>
      )}
    </Card>
  );
}
