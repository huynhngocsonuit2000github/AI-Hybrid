import { Component, OnDestroy, OnInit, inject, signal } from '@angular/core';
import { DatePipe, DecimalPipe } from '@angular/common';
import { RouterLink } from '@angular/router';
import { Subscription } from 'rxjs';
import { ApiService } from '../../core/api.service';
import { RealtimeService } from '../../core/realtime.service';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

@Component({
  selector: 'fc-overview-dashboard',
  standalone: true,
  imports: [RouterLink, DatePipe, DecimalPipe, StatusBadgeComponent],
  template: `
    <div class="space-y-6">
      <div class="flex flex-wrap items-center justify-between gap-4">
        <div>
          <h1 class="text-xl font-semibold text-zinc-900 dark:text-zinc-100">Dashboard & System Health</h1>
          <p class="text-sm text-zinc-500 dark:text-zinc-400">Unified operational overview across worker containers, scheduler readiness, Jira requirement sync, and infrastructure health.</p>
        </div>
        <button type="button" (click)="load()"
                class="px-3.5 py-2 text-xs font-medium rounded-md border border-zinc-200 dark:border-zinc-800 hover:bg-zinc-100 dark:hover:bg-zinc-900">
          Refresh
        </button>
      </div>

      @if (error()) {
        <div class="px-4 py-3 rounded-lg border border-rose-200 dark:border-rose-900 bg-rose-50 dark:bg-rose-950/40 text-sm text-rose-700 dark:text-rose-300">
          {{ error() }}
        </div>
      }

      @if (loading() && !data()) {
        <div class="text-sm text-zinc-500">Loading infrastructure state...</div>
      } @else if (data(); as d) {
        <!-- Top KPI Grid -->
        <div class="grid grid-cols-1 sm:grid-cols-2 xl:grid-cols-4 gap-4">
          <a routerLink="/workers/instances" class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 hover:border-zinc-400 dark:hover:border-zinc-600 block">
            <div class="text-xs uppercase tracking-wider text-zinc-500 font-medium">Managed Workers</div>
            <div class="mt-2 flex items-baseline justify-between gap-2">
              <span class="text-2xl font-semibold font-mono">{{ d.workers.running }} / {{ d.workers.totalManaged }}</span>
              <fc-status-badge
                [status]="d.workers.running === 0 ? 'Stopped' : (d.workers.busy > 0 ? 'Coding' : (d.workers.free > 0 ? 'Ready' : 'Warning'))"
                [label]="d.workers.running === 0 ? 'Offline' : ((d.workers.busy ?? 0) + ' Busy · ' + (d.workers.free ?? 0) + ' Free')">
              </fc-status-badge>
            </div>
            <div class="mt-2 text-xs text-zinc-500">Busy: {{ d.workers.busy ?? 0 }} · Free: {{ d.workers.free ?? 0 }} · Auth: {{ d.workers.authenticated }}/{{ d.workers.totalManaged }} · Pool: {{ d.workers.inPool }}</div>
          </a>

          <a routerLink="/control-center/queue" class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 hover:border-zinc-400 dark:hover:border-zinc-600 block">
            <div class="text-xs uppercase tracking-wider text-zinc-500 font-medium">Execution Queue</div>
            <div class="mt-2 flex items-baseline justify-between gap-2">
              <span class="text-2xl font-semibold font-mono">{{ d.queue.active }} active</span>
              <fc-status-badge [status]="d.queue.dispatchPaused ? 'Paused' : 'Running'" [label]="d.queue.dispatchPaused ? 'Paused' : 'Dispatching'"></fc-status-badge>
            </div>
            <div class="mt-2 text-xs text-zinc-500">Queued: {{ d.queue.queued }} · Recovery: {{ d.queue.recoveryRequired }} · Failed: {{ d.queue.failed }}</div>
          </a>

          <a routerLink="/workers/instances" class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 hover:border-zinc-400 dark:hover:border-zinc-600 block">
            <div class="text-xs uppercase tracking-wider text-zinc-500 font-medium">AI Accounts</div>
            <div class="mt-2 flex items-baseline justify-between gap-2">
              <span class="text-2xl font-semibold font-mono">{{ d.aiAccounts.enabled }} / {{ d.aiAccounts.total }}</span>
              @if (d.aiAccounts.total === 0) {
                <fc-status-badge status="Warning" label="Unconfigured"></fc-status-badge>
              } @else if (d.aiAccounts.enabled === 0) {
                <fc-status-badge status="Paused" label="Disabled"></fc-status-badge>
              } @else if (d.aiAccounts.inCooldown > 0) {
                <fc-status-badge status="Cooldown" [label]="d.aiAccounts.inCooldown + ' Cooldown'"></fc-status-badge>
              } @else {
                <fc-status-badge status="Ok" label="Healthy"></fc-status-badge>
              }
            </div>
            <div class="mt-2 text-xs text-zinc-500">Enabled Projects: {{ d.projects.enabled }} / {{ d.projects.total }}</div>
          </a>

          <a routerLink="/requirements" class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 hover:border-zinc-400 dark:hover:border-zinc-600 block">
            <div class="text-xs uppercase tracking-wider text-zinc-500 font-medium">Requirement Sync</div>
            <div class="mt-2 flex items-baseline justify-between gap-2">
              <span class="text-2xl font-semibold font-mono">{{ d.requirementSync.completedCount }}</span>
              <fc-status-badge [status]="d.requirementSync.source.isEnabled ? 'Running' : 'Paused'" [label]="d.requirementSync.source.isEnabled ? 'Polling' : 'Paused'"></fc-status-badge>
            </div>
            <div class="mt-2 text-xs text-zinc-500">Pending: {{ d.requirementSync.pendingCount }} · Failed: {{ d.requirementSync.failedOrBlockedCount }} · Jira: {{ d.requirementSync.createdJiraTicketsCount }}</div>
          </a>
        </div>

        <!-- Execution Capacity & Utilization Dashboard -->
        @if (d.executionDashboard; as ed) {
          <div class="p-5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-4">
            <div class="flex flex-wrap items-center justify-between gap-2">
              <div>
                <h2 class="text-xs font-semibold uppercase tracking-wider text-zinc-500">Execution Capacity &amp; Utilization</h2>
                <p class="text-xs text-zinc-500 mt-0.5">Work-conserving scheduler capacity, queue readiness, and explicit per-worker status.</p>
              </div>
              <div class="flex items-center gap-2 text-xs font-mono">
                <fc-status-badge [status]="ed.concurrencyMode === 'Auto' ? 'Ready' : 'Running'"
                                 [label]="'Concurrency: ' + ed.concurrencyMode + ' (' + ed.effectiveConcurrencyLimit + (ed.configuredConcurrencyLimit && ed.concurrencyMode !== 'Auto' ? '/' + ed.configuredConcurrencyLimit : '') + ')'">
                </fc-status-badge>
                <a routerLink="/settings/general" class="text-zinc-500 hover:underline font-sans">Configure →</a>
              </div>
            </div>

            <div class="grid grid-cols-2 sm:grid-cols-3 lg:grid-cols-5 xl:grid-cols-9 gap-2.5 text-xs">
              <div class="p-3 rounded-md border border-zinc-200 dark:border-zinc-800 bg-zinc-50/70 dark:bg-zinc-950/40">
                <div class="text-[10px] uppercase text-zinc-500">Total Workers</div>
                <div class="text-xl font-mono font-semibold mt-1">{{ ed.totalWorkers }}</div>
              </div>
              <div class="p-3 rounded-md border border-zinc-200 dark:border-zinc-800 bg-zinc-50/70 dark:bg-zinc-950/40">
                <div class="text-[10px] uppercase text-zinc-500">Eligible Workers</div>
                <div class="text-xl font-mono font-semibold mt-1 text-emerald-600">{{ ed.eligibleWorkers }}</div>
              </div>
              <div class="p-3 rounded-md border border-zinc-200 dark:border-zinc-800 bg-zinc-50/70 dark:bg-zinc-950/40">
                <div class="text-[10px] uppercase text-zinc-500">Busy Workers</div>
                <div class="text-xl font-mono font-semibold mt-1 text-sky-600">{{ ed.busyWorkers }}</div>
              </div>
              <div class="p-3 rounded-md border border-zinc-200 dark:border-zinc-800 bg-zinc-50/70 dark:bg-zinc-950/40">
                <div class="text-[10px] uppercase text-zinc-500">Idle Eligible</div>
                <div class="text-xl font-mono font-semibold mt-1">{{ ed.idleEligibleWorkers }}</div>
              </div>
              <div class="p-3 rounded-md border border-zinc-200 dark:border-zinc-800 bg-zinc-50/70 dark:bg-zinc-950/40">
                <div class="text-[10px] uppercase text-zinc-500">Unavailable</div>
                <div class="text-xl font-mono font-semibold mt-1 text-amber-600">{{ ed.unavailableWorkers }}</div>
              </div>
              <div class="p-3 rounded-md border border-zinc-200 dark:border-zinc-800 bg-zinc-50/70 dark:bg-zinc-950/40">
                <div class="text-[10px] uppercase text-zinc-500">Runnable Tasks</div>
                <div class="text-xl font-mono font-semibold mt-1 text-emerald-600">{{ ed.runnableTasks }}</div>
              </div>
              <div class="p-3 rounded-md border border-zinc-200 dark:border-zinc-800 bg-zinc-50/70 dark:bg-zinc-950/40">
                <div class="text-[10px] uppercase text-zinc-500">Dep. Blocked</div>
                <div class="text-xl font-mono font-semibold mt-1 text-rose-600">{{ ed.dependencyBlockedTasks }}</div>
              </div>
              <div class="p-3 rounded-md border border-zinc-200 dark:border-zinc-800 bg-zinc-50/70 dark:bg-zinc-950/40">
                <div class="text-[10px] uppercase text-zinc-500">Effective Limit</div>
                <div class="text-xl font-mono font-semibold mt-1">{{ ed.effectiveConcurrencyLimit }}</div>
              </div>
              <div class="p-3 rounded-md border border-zinc-200 dark:border-zinc-800 bg-zinc-50/70 dark:bg-zinc-950/40">
                <div class="text-[10px] uppercase text-zinc-500">Utilization</div>
                <div class="text-xl font-mono font-semibold mt-1">{{ ed.workerUtilizationPercent | number:'1.0-1' }}%</div>
              </div>
            </div>

            @if (ed.workerStatuses?.length > 0) {
              <div class="grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-3 gap-2 text-xs">
                @for (ws of ed.workerStatuses; track ws.workerId) {
                  <div class="p-2.5 rounded border border-zinc-200 dark:border-zinc-800 flex items-center justify-between gap-2">
                    <div class="min-w-0">
                      <a [routerLink]="['/workers/instances', ws.workerId]" class="font-medium hover:underline">{{ ws.displayName }}</a>
                      <div class="text-[11px] text-zinc-500 truncate">
                        @if (ws.status === 'Busy') {
                          Executing {{ ws.activeIssueKey }} ({{ ws.activeExecutionType }})
                        } @else {
                          {{ ws.idleReason || ws.idleCategory }}
                        }
                      </div>
                    </div>
                    <fc-status-badge [status]="ws.status === 'Busy' ? 'Coding' : (ws.status === 'Idle' ? 'Ready' : 'Warning')"
                                     [label]="ws.status === 'Busy' ? 'Busy' : (ws.idleCategory || ws.status)">
                    </fc-status-badge>
                  </div>
                }
              </div>
            }
          </div>
        }

        <!-- Combined System Health & Host Resources -->
        <div class="grid grid-cols-1 lg:grid-cols-3 gap-4 text-sm">
          <div class="p-5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-3">
            <div class="text-xs font-semibold uppercase tracking-wider text-zinc-500">Core Services & Health</div>
            <div class="flex items-center justify-between"><span>SQLite WAL Database</span><fc-status-badge status="Ready" label="Connected"></fc-status-badge></div>
            <div class="flex items-center justify-between"><span>SignalR Realtime Hub</span><fc-status-badge [status]="realtime.connected() ? 'Running' : 'Warning'" [label]="realtime.connected() ? 'Connected' : 'Disconnected'"></fc-status-badge></div>
            <div class="flex items-center justify-between"><span>Execution Dispatcher</span><fc-status-badge [status]="d.queue.dispatchPaused ? 'Paused' : 'Running'" [label]="d.queue.dispatchPaused ? 'Paused' : 'Active'"></fc-status-badge></div>
            <div class="flex items-center justify-between"><span>Requirement Polling</span><fc-status-badge [status]="d.requirementSync.source.isEnabled ? 'Running' : 'Paused'" [label]="d.requirementSync.source.isEnabled ? 'Enabled' : 'Paused'"></fc-status-badge></div>
          </div>

          <div class="p-5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-3">
            <div class="flex items-center justify-between">
              <span class="text-xs font-semibold uppercase tracking-wider text-zinc-500">Execution Policies & Integrations</span>
              <a routerLink="/settings/integrations" class="text-xs text-zinc-500 hover:underline">Configure →</a>
            </div>
            <div class="flex items-center justify-between"><span>Google Antigravity Headless</span><fc-status-badge [status]="d.systemHealth.agyEnabled ? 'Ok' : 'Unknown'" [label]="d.systemHealth.agyEnabled ? 'Enabled' : 'Disabled'"></fc-status-badge></div>
            <div class="flex items-center justify-between"><span>OpenAI Codex Exec</span><fc-status-badge [status]="d.systemHealth.codexEnabled ? 'Ok' : 'Unknown'" [label]="d.systemHealth.codexEnabled ? 'Enabled' : 'Disabled'"></fc-status-badge></div>
            <div class="flex items-center justify-between"><span>Jira REST Credentials</span><fc-status-badge [status]="d.systemHealth.jiraConfigured ? 'Ok' : 'Warning'" [label]="d.systemHealth.jiraConfigured ? 'Configured' : 'Not Configured'"></fc-status-badge></div>
            <div class="flex items-center justify-between"><span>n8n Runner API Key</span><fc-status-badge [status]="d.systemHealth.runnerApiKeyConfigured ? 'Ok' : 'Warning'" [label]="d.systemHealth.runnerApiKeyConfigured ? 'Configured' : 'Unset'"></fc-status-badge></div>
          </div>

          <div class="p-5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-3">
            <div class="text-xs font-semibold uppercase tracking-wider text-zinc-500">Host Resources</div>
            @if (d.hostMetrics) {
              <div class="space-y-2.5 text-sm">
                <div class="flex justify-between"><span class="text-zinc-500">Collector Scope</span><span class="font-mono text-xs">{{ d.hostMetrics.scope }}</span></div>
                <div class="flex justify-between"><span class="text-zinc-500">CPU Usage</span><span class="font-mono">{{ d.hostMetrics.cpuPercent | number:'1.1-1' }}%</span></div>
                <div class="flex justify-between"><span class="text-zinc-500">Memory Usage</span><span class="font-mono">{{ (d.hostMetrics.memoryUsedBytes / 1048576) | number:'1.0-0' }} / {{ (d.hostMetrics.memoryTotalBytes / 1048576) | number:'1.0-0' }} MiB</span></div>
              </div>
            } @else {
              <div class="text-sm text-zinc-500">Host telemetry awaiting worker collector sample.</div>
            }
          </div>
        </div>

        <!-- Canonical Pipeline Quality Stages -->
        @if (qgOverview(); as qg) {
          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-3">
            <div class="flex items-center justify-between">
              <div class="text-xs font-semibold uppercase tracking-wider text-zinc-500">Quality Gate Pipeline Stages</div>
              <a routerLink="/control-center/executions" class="text-xs text-zinc-500 hover:text-zinc-900 dark:hover:text-zinc-100">Inspect Tickets &amp; Screenshots →</a>
            </div>
            <div class="grid grid-cols-2 sm:grid-cols-4 lg:grid-cols-8 gap-2 text-xs">
              @for (stage of stageKeys; track stage) {
                <div class="p-2.5 rounded border border-zinc-200 dark:border-zinc-800 bg-zinc-50/70 dark:bg-zinc-950/40">
                  <div class="text-[10px] text-zinc-500 truncate" [title]="stage">{{ stage }}</div>
                  <div class="text-lg font-mono font-semibold mt-0.5">{{ qg.stageCounts?.[stage] ?? 0 }}</div>
                </div>
              }
            </div>
          </div>
        }

        <!-- Recent Events -->
        <div class="rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 overflow-hidden">
          <div class="px-4 py-3 border-b border-zinc-200 dark:border-zinc-800 flex items-center justify-between">
            <h2 class="text-xs font-semibold uppercase tracking-wider text-zinc-600 dark:text-zinc-400">Recent Orchestration Events</h2>
            <a routerLink="/settings/logs" class="text-xs text-zinc-500 hover:text-zinc-900 dark:hover:text-zinc-100">System Logs →</a>
          </div>
          <div class="divide-y divide-zinc-200 dark:divide-zinc-800 max-h-72 overflow-y-auto">
            @if (d.recentLogs?.length === 0) {
              <div class="p-4 text-sm text-zinc-500">No events recorded yet.</div>
            }
            @for (log of d.recentLogs; track $index) {
              <div class="px-4 py-2.5 text-sm flex items-center justify-between gap-3">
                <div class="flex items-center gap-2.5 min-w-0">
                  <span class="font-mono text-xs text-zinc-400 shrink-0">{{ log.outcome }}</span>
                  @if (log.issueKey) {
                    <span class="px-1.5 py-0.5 rounded bg-zinc-100 dark:bg-zinc-800 font-mono text-xs">{{ log.issueKey }}</span>
                  }
                  <span class="truncate text-zinc-800 dark:text-zinc-200">{{ log.message }}</span>
                </div>
                <span class="text-xs font-mono text-zinc-400 shrink-0">{{ log.timestamp | date:'shortTime' }}</span>
              </div>
            }
          </div>
        </div>
      }
    </div>
  `
})
export class OverviewDashboardComponent implements OnInit, OnDestroy {
  private readonly api = inject(ApiService);
  private readonly realtime = inject(RealtimeService);
  private sub?: Subscription;

  readonly data = signal<any>(null);
  readonly qgOverview = signal<any>(null);
  readonly loading = signal(false);
  readonly error = signal('');
  readonly stageKeys = [
    'Coding',
    'Build Verification',
    'Functional QA',
    'Visual QA',
    'Fixing',
    'Ready for Merge',
    'Deployed and Verified',
    'Blocked'
  ];

  ngOnInit() {
    this.load();
    this.sub = this.realtime.events$.subscribe(() => this.load());
  }

  ngOnDestroy() {
    this.sub?.unsubscribe();
  }

  async load() {
    this.loading.set(true);
    this.error.set('');
    try {
      const [overview, qg] = await Promise.all([
        this.api.getOverview(),
        this.api.getQualityGatesOverview().catch(() => null)
      ]);
      this.data.set(overview);
      this.qgOverview.set(qg);
    } catch (err: any) {
      this.error.set(err?.error?.error || err?.message || 'Failed loading overview');
    } finally {
      this.loading.set(false);
    }
  }
}
