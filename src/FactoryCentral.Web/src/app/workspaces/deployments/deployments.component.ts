import { DatePipe } from '@angular/common';
import { Component, computed, DestroyRef, inject, OnInit, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { auditTime, filter, interval, merge } from 'rxjs';
import { ApiService } from '../../core/api.service';
import {
  DeploymentEvidence, DeploymentJob, DeploymentMode, DeploymentOptions, DeploymentPlan, DeploymentRuntime, DeploymentTarget
} from '../../core/deployment.models';
import { PoolWorkerView, ProjectConfigView } from '../../core/models';
import { RealtimeService } from '../../core/realtime.service';
import { DetailDrawerComponent } from '../../shared/detail-drawer.component';

const deploymentStages = ['Pending', 'WaitingForWorker', 'WaitingForGitHub', 'Analyzing', 'AwaitingApproval', 'PreparingConfiguration',
  'WaitingForMerge', 'Building', 'Deploying', 'Verifying', 'RollingBack'];
const runtimeStages = ['Building', 'Deploying', 'Verifying', 'RollingBack'];
const tabs = ['Overview', 'Configuration', 'Services', 'Environment', 'History', 'Logs', 'AI Analysis', 'Verification'] as const;
type DeploymentTab = typeof tabs[number];

function parse<T>(value: string | undefined, fallback: T): T {
  if (!value) return fallback;
  try { return JSON.parse(value) as T; } catch { return fallback; }
}

@Component({
  selector: 'fc-deployments',
  standalone: true,
  imports: [DatePipe, FormsModule, DetailDrawerComponent],
  templateUrl: './deployments.component.html',
  styleUrl: './deployments.component.css'
})
export class DeploymentsComponent implements OnInit {
  private readonly api = inject(ApiService);
  private readonly realtime = inject(RealtimeService);
  private readonly destroy = inject(DestroyRef);
  readonly rows = signal<DeploymentTarget[]>([]);
  readonly projects = signal<ProjectConfigView[]>([]);
  readonly workers = signal<PoolWorkerView[]>([]);
  readonly history = signal<DeploymentJob[]>([]);
  readonly selectedId = signal<string | null>(null);
  readonly focusedJob = signal<DeploymentJob | null>(null);
  readonly tab = signal<DeploymentTab>('Overview');
  readonly tabs = tabs;
  readonly wizard = signal<'select' | 'target' | null>(null);
  readonly busy = signal(false);
  readonly loading = signal(true);
  readonly error = signal('');
  readonly listError = signal('');
  readonly historyError = signal('');
  readonly notice = signal('');
  readonly filter = signal('');
  readonly runtime = signal<DeploymentRuntime | null>(null);
  readonly globalAutoApprove = signal(false);
  readonly selected = computed(() => this.rows().find(r => r.configuration.id === this.selectedId()));
  readonly plan = computed(() => parse<DeploymentPlan | null>(this.focusedJob()?.planJson, null));
  readonly evidence = computed(() => parse<DeploymentEvidence[]>(this.focusedJob()?.verificationJson, []));
  readonly services = computed(() => parse<{ containers?: { name: string; state: string; health: string }[]; resources?: string }>(
    this.focusedJob()?.servicesJson, {}));
  readonly filtered = computed(() => this.rows().filter(r => [r.projectName, this.modeLabel(r.configuration.mode), this.targetStatus(r)]
    .join(' ').toLowerCase().includes(this.filter().trim().toLowerCase())));
  readonly metrics = computed(() => {
    const targets = this.rows().map(r => r.configuration);
    return [
      { label: 'Total applications', value: new Set(targets.map(t => t.projectId)).size },
      { label: 'Running', value: targets.filter(t => t.status === 'Running').length },
      { label: 'Deploying', value: targets.filter(t => runtimeStages.includes(t.status)).length },
      { label: 'Failed', value: this.rows().filter(r => ['Failed', 'Unhealthy'].includes(this.targetStatus(r))).length },
      { label: 'Stopped', value: targets.filter(t => t.status === 'Stopped').length },
      { label: 'Auto deploy enabled', value: targets.filter(t => t.autoDeploy).length }
    ];
  });

  projectId = '';
  form = this.defaultOptions();
  editing = false;
  readiness = '';
  probes = '';
  environment = '';
  references = '';
  secretName = '';
  secretValue = '';
  historyPage = 0;
  private followLatest = true;
  private refreshing = false;

  ngOnInit() {
    void this.refresh();
    void this.loadOptions();
    merge(interval(12_000), this.realtime.events$.pipe(filter(e => e.name === 'deployment.changed')))
      .pipe(auditTime(450), takeUntilDestroyed(this.destroy))
      .subscribe(() => void this.refresh());
    this.realtime.events$.pipe(filter(e => e.name === 'settings.updated'), takeUntilDestroyed(this.destroy))
      .subscribe(() => void this.loadSettings());
  }

  private async loadOptions() {
    try {
      const [projects, workers, settings] = await Promise.all([this.api.listProjects(), this.api.listPool(), this.api.getSettings()]);
      this.projects.set(projects);
      this.workers.set(workers.filter(w => w.worker.isManagedWorker));
      this.globalAutoApprove.set(!!settings?.general?.autoApproveDeployments);
    } catch (error) { this.showError(error); }
  }

  private async loadSettings() {
    try {
      const settings = await this.api.getSettings();
      this.globalAutoApprove.set(!!settings?.general?.autoApproveDeployments);
    } catch { /* non-critical */ }
  }

  async refresh() {
    if (this.refreshing) return;
    this.refreshing = true;
    try {
      this.rows.set(await this.api.listDeployments());
      this.listError.set('');
      const selectedId = this.selectedId();
      if (selectedId) {
        await this.loadHistory(selectedId);
        if (this.tab() === 'Services') await this.loadRuntime(selectedId);
      }
    } catch (error) { this.listError.set(this.errorMessage(error)); }
    finally {
      this.loading.set(false);
      this.refreshing = false;
    }
  }

  openWizard(row?: DeploymentTarget) {
    this.error.set('');
    this.notice.set('');
    this.selectedId.set(null);
    this.editing = !!row;
    this.form = this.defaultOptions();
    this.projectId = row?.configuration.projectId ?? '';
    if (row) {
      const c = row.configuration;
      this.form = { ...this.form, mode: c.mode, sourceBranch: c.sourceBranch, environment: c.environment,
        autoDeploy: c.autoDeploy, autoBootstrap: c.autoBootstrap, autoApprove: !!c.autoApprove, targetAuthorized: c.targetAuthorized,
        publishKnowledge: c.publishKnowledge, publishUrl: c.publishUrl, preferredWorkerId: c.preferredWorkerId,
        localPort: c.localPort, maxRecoveryAttempts: c.maxRecoveryAttempts };
    }
    this.readiness = parse<string[]>(row?.configuration.readinessFilesJson, []).join('\n');
    this.probes = parse<DeploymentOptions['probes']>(row?.configuration.probesJson, [])
      .map(p => p.expectedContent ? p.path + ' | ' + p.expectedContent : p.path).join('\n');
    this.environment = this.formatEntries(row?.configuration.environmentJson);
    this.references = this.formatEntries(row?.configuration.secretReferencesJson);
    this.wizard.set(row ? 'target' : 'select');
  }

  chooseTarget() {
    const project = this.projects().find(p => p.project.id === this.projectId);
    if (!project) return;
    const existing = this.rows().find(r => r.configuration.projectId === this.projectId && r.configuration.mode === this.form.mode);
    if (existing) {
      this.openWizard(existing);
      return;
    }
    this.form.sourceBranch = project.project.defaultBranch;
    this.wizard.set('target');
  }

  async saveTarget(analyze: boolean) {
    await this.perform(async () => {
      const input: DeploymentOptions = {
        ...this.form,
        readinessFiles: this.lines(this.readiness),
        probes: this.lines(this.probes).map(line => {
          const separator = line.indexOf('|');
          return separator < 0 ? { path: line } : { path: line.slice(0, separator).trim(), expectedContent: line.slice(separator + 1).trim() };
        }),
        environmentVariables: this.form.mode === 'DockerCompose' ? this.readEntries(this.environment) : {},
        secretReferences: this.form.mode === 'DockerCompose' ? this.readEntries(this.references) : {}
      };
      const saved = await this.api.saveDeployment(this.projectId, input);
      this.wizard.set(null);
      this.notice.set('Deployment settings saved.');
      if (analyze) {
        const job = await this.api.queueDeployment(saved.id, 'Analyze');
        this.focusedJob.set(job);
      }
      this.selectedId.set(saved.id);
      this.historyPage = 0;
      this.followLatest = true;
      this.tab.set(analyze ? 'AI Analysis' : 'Overview');
      await this.refresh();
    });
  }

  openDetails(row: DeploymentTarget, tab: DeploymentTab = 'Overview') {
    this.error.set('');
    this.selectedId.set(row.configuration.id);
    this.setTab(tab);
    this.focusedJob.set(null);
    this.history.set([]);
    this.historyError.set('');
    this.historyPage = 0;
    this.followLatest = true;
    this.secretName = '';
    this.secretValue = '';
    void this.loadHistory(row.configuration.id);
  }

  closeDetails() {
    this.selectedId.set(null);
    this.secretValue = '';
  }

  async openJob(job: DeploymentJob, tab: DeploymentTab) {
    this.focusedJob.set(job);
    this.followLatest = false;
    this.tab.set(tab);
    const id = this.selectedId();
    if (id) await this.loadHistory(id);
  }

  setTab(tab: DeploymentTab) {
    this.tab.set(tab);
    if (tab !== 'Services') return;
    this.runtime.set(null);
    const id = this.selectedId();
    if (id) void this.loadRuntime(id);
  }

  private async loadRuntime(id: string) {
    try {
      const observation = await this.api.deploymentRuntime(id);
      if (this.selectedId() === id && this.tab() === 'Services') this.runtime.set(observation);
    } catch (error) { this.showError(error); }
  }

  async nextHistory(delta: number) {
    const id = this.selectedId();
    if (!id) return;
    this.historyPage = Math.max(0, this.historyPage + delta);
    await this.loadHistory(id);
  }

  private async loadHistory(id: string) {
    const page = this.historyPage;
    try {
      const history = await this.api.deploymentHistory(id, page * 20);
      if (this.selectedId() !== id || this.historyPage !== page) return;
      this.historyError.set('');
      this.history.set(history);
      const focus = this.focusedJob();
      if (this.followLatest && page === 0) this.focusedJob.set(history[0] ?? null);
      else if (focus) {
        const job = history.find(j => j.id === focus.id) ?? await this.api.deploymentJob(focus.id);
        if (this.selectedId() === id && this.focusedJob()?.id === focus.id) this.focusedJob.set(job);
      }
    } catch (error) {
      if (this.selectedId() === id && this.historyPage === page) this.historyError.set(this.errorMessage(error));
    }
  }

  async queue(row: DeploymentTarget, operation: string, historyJob?: DeploymentJob) {
    await this.perform(async () => {
      const job = await this.api.queueDeployment(row.configuration.id, operation, historyJob?.id);
      this.openDetails(row, operation === 'Analyze' || operation === 'Regenerate' ? 'AI Analysis' : 'Overview');
      this.focusedJob.set(job);
      this.notice.set(operation + ' queued.');
      await this.refresh();
    });
  }

  async approve(job: DeploymentJob, decision: 'Approve' | 'Reject') {
    await this.perform(async () => {
      this.focusedJob.set(await this.api.decideDeploymentPlan(job, decision));
      this.notice.set(decision === 'Approve' ? 'Plan approved. Runner will prepare the pull request or deploy the approved configuration.' : 'Plan rejected.');
      await this.refresh();
    });
  }

  async cancel(job: DeploymentJob) {
    await this.perform(async () => {
      await this.api.cancelDeployment(job.id);
      await this.refresh();
    });
  }

  async storeSecret(row: DeploymentTarget) {
    await this.perform(async () => {
      await this.api.saveDeploymentSecret(row.configuration.id, this.secretName.trim(), this.secretValue);
      this.secretName = '';
      this.secretValue = '';
      this.notice.set('Encrypted secret saved.');
      await this.refresh();
    });
  }

  modeLabel(mode: DeploymentMode) { return mode === 'GitHubPages' ? 'GitHub Pages' : 'Local Docker Compose'; }
  realtimeLabel() { return this.realtime.connected() ? 'Live updates' : 'Refreshes every 12 seconds'; }
  active(job?: DeploymentJob | null) { return !!job && deploymentStages.includes(job.status); }
  targetStatus(row: DeploymentTarget) {
    const latest = row.latest;
    if (latest && (this.active(latest) || !row.configuration.currentCommitSha)) return latest.status;
    return row.configuration.status;
  }
  label(status: string) {
    return status.replace(/([a-z])([A-Z])/g, '$1 $2');
  }
  tone(status: string) {
    if (['Running', 'Healthy', 'Succeeded', 'Published'].includes(status)) return 'good';
    if (['Failed', 'Unhealthy', 'Rejected'].includes(status)) return 'bad';
    if (deploymentStages.includes(status)) return 'progress';
    return 'neutral';
  }
  environmentNames(row: DeploymentTarget) { return Object.keys(parse(row.configuration.environmentJson, {})); }
  secretRefs(row: DeploymentTarget) { return Object.entries(parse<Record<string, string>>(row.configuration.secretReferencesJson, {})); }
  short(sha?: string) { return sha?.slice(0, 8) || '—'; }
  duration(job: DeploymentJob) {
    if (!job.startedAt || !job.completedAt) return '—';
    const seconds = Math.max(0, Math.round((job.completedAt - job.startedAt) / 1000));
    return seconds < 60 ? seconds + 's' : Math.floor(seconds / 60) + 'm ' + seconds % 60 + 's';
  }

  private defaultOptions(): DeploymentOptions {
    return { mode: 'DockerCompose', sourceBranch: '', environment: 'production', autoDeploy: false, autoBootstrap: false,
      autoApprove: false, targetAuthorized: false, publishKnowledge: false, publishUrl: false, preferredWorkerId: null, readinessFiles: [], probes: [],
      environmentVariables: {}, secretReferences: {}, localPort: 0, maxRecoveryAttempts: 1 };
  }

  private lines(input: string) { return input.split(/\r?\n/).map(s => s.trim()).filter(Boolean); }
  private formatEntries(input?: string) {
    return Object.entries(parse<Record<string, string>>(input, {})).map(([name, value]) => name + '=' + value).join('\n');
  }
  private readEntries(input: string) {
    const entries = Object.create(null) as Record<string, string>;
    for (const line of this.lines(input)) {
      const index = line.indexOf('=');
      const name = line.slice(0, index).trim();
      if (index <= 0 || name in entries) throw new Error('Use one unique NAME=value entry per line.');
      entries[name] = line.slice(index + 1);
    }
    return entries;
  }
  private showError(error: unknown) {
    this.error.set(this.errorMessage(error));
  }
  private errorMessage(error: unknown) {
    const e = error as { status?: number; error?: { error?: string }; message?: string } | null;
    if (e?.status === 0) return 'Cannot reach Factory Central. Status will refresh when the connection returns.';
    return e?.error?.error || e?.message || 'The deployment request failed.';
  }
  private async perform(operation: () => Promise<void>) {
    if (this.busy()) return;
    this.busy.set(true);
    this.error.set('');
    this.notice.set('');
    try { await operation(); }
    catch (error) { this.showError(error); }
    finally { this.busy.set(false); }
  }
}
