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
      <div class="flex items-center justify-between gap-4">
        <div>
          <h1 class="text-lg font-semibold text-zinc-900 dark:text-zinc-100">Global Dashboard</h1>
          <p class="text-xs text-zinc-500 dark:text-zinc-400">Unified operational state across worker infrastructure, execution orchestration, and requirement sync.</p>
        </div>
        <button type="button" (click)="load()"
                class="px-3 py-1.5 text-xs rounded border border-zinc-200 dark:border-zinc-800 hover:bg-zinc-100 dark:hover:bg-zinc-900">
          Refresh
        </button>
      </div>

      @if (error()) {
        <div class="px-4 py-3 rounded border border-rose-200 dark:border-rose-900 bg-rose-50 dark:bg-rose-950/40 text-xs text-rose-700 dark:text-rose-300">
          {{ error() }}
        </div>
      }

      @if (loading() && !data()) {
        <div class="text-xs text-zinc-500">Loading infrastructure state...</div>
      } @else if (data(); as d) {
        <div class="grid grid-cols-1 md:grid-cols-2 lg:grid-cols-4 gap-3">
          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
            <div class="text-[11px] uppercase tracking-wider text-zinc-500 font-medium">Managed Workers</div>
            <div class="mt-2 flex items-baseline justify-between">
              <span class="text-2xl font-semibold font-mono">{{ d.workers.running }} / {{ d.workers.totalManaged }}</span>
              <fc-status-badge [status]="d.workers.running > 0 ? 'Running' : 'Stopped'" label="Running"></fc-status-badge>
            </div>
            <div class="mt-2 text-[11px] text-zinc-500">Pool: {{ d.workers.inPool }} · Paused: {{ d.workers.pausedInPool }} · Draining: {{ d.workers.draining }}</div>
          </div>

          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
            <div class="text-[11px] uppercase tracking-wider text-zinc-500 font-medium">Execution Queue</div>
            <div class="mt-2 flex items-baseline justify-between">
              <span class="text-2xl font-semibold font-mono">{{ d.queue.active }} active</span>
              <fc-status-badge [status]="d.queue.dispatchPaused ? 'Paused' : 'Running'" [label]="d.queue.dispatchPaused ? 'Paused' : 'Dispatching'"></fc-status-badge>
            </div>
            <div class="mt-2 text-[11px] text-zinc-500">Queued: {{ d.queue.queued }} · Recovery: {{ d.queue.recoveryRequired }} · Failed: {{ d.queue.failed }}</div>
          </div>

          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
            <div class="text-[11px] uppercase tracking-wider text-zinc-500 font-medium">AI Accounts</div>
            <div class="mt-2 flex items-baseline justify-between">
              <span class="text-2xl font-semibold font-mono">{{ d.aiAccounts.enabled }} / {{ d.aiAccounts.total }}</span>
              <fc-status-badge [status]="d.aiAccounts.inCooldown > 0 ? 'Cooldown' : 'Ok'" [label]="d.aiAccounts.inCooldown > 0 ? d.aiAccounts.inCooldown + ' Cooldown' : 'Healthy'"></fc-status-badge>
            </div>
            <div class="mt-2 text-[11px] text-zinc-500">Configured projects: {{ d.projects.enabled }} / {{ d.projects.total }} enabled</div>
          </div>

          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
            <div class="text-[11px] uppercase tracking-wider text-zinc-500 font-medium">Requirement Sync</div>
            <div class="mt-2 flex items-baseline justify-between">
              <span class="text-2xl font-semibold font-mono">{{ d.requirementSync.completedCount }}</span>
              <fc-status-badge [status]="d.requirementSync.source.isEnabled ? 'Running' : 'Paused'" [label]="d.requirementSync.source.isEnabled ? 'Polling' : 'Paused'"></fc-status-badge>
            </div>
            <div class="mt-2 text-[11px] text-zinc-500">Pending: {{ d.requirementSync.pendingCount }} · Failed: {{ d.requirementSync.failedOrBlockedCount }} · Jira: {{ d.requirementSync.createdJiraTicketsCount }}</div>
          </div>
        </div>

        <div class="grid grid-cols-1 lg:grid-cols-3 gap-4">
          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
            <div class="flex items-center justify-between mb-3">
              <h2 class="text-xs font-semibold uppercase tracking-wider text-zinc-600 dark:text-zinc-400">Host Resources</h2>
              <a routerLink="/overview/health" class="text-xs text-zinc-500 hover:text-zinc-900 dark:hover:text-zinc-100">System Health →</a>
            </div>
            @if (d.hostMetrics) {
              <div class="space-y-2 text-xs">
                <div class="flex justify-between"><span class="text-zinc-500">Scope</span><span class="font-mono">{{ d.hostMetrics.scope }}</span></div>
                <div class="flex justify-between"><span class="text-zinc-500">CPU</span><span class="font-mono">{{ d.hostMetrics.cpuPercent | number:'1.1-1' }}%</span></div>
                <div class="flex justify-between"><span class="text-zinc-500">Memory</span><span class="font-mono">{{ (d.hostMetrics.memoryUsedBytes / 1048576) | number:'1.0-0' }} / {{ (d.hostMetrics.memoryTotalBytes / 1048576) | number:'1.0-0' }} MiB</span></div>
              </div>
            } @else {
              <div class="text-xs text-zinc-500">Host telemetry awaiting worker collector sample (not fabricated).</div>
            }
          </div>

          <div class="lg:col-span-2 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 overflow-hidden">
            <div class="px-4 py-3 border-b border-zinc-200 dark:border-zinc-800 flex items-center justify-between">
              <h2 class="text-xs font-semibold uppercase tracking-wider text-zinc-600 dark:text-zinc-400">Recent Orchestration Events</h2>
              <a routerLink="/settings/logs" class="text-xs text-zinc-500 hover:text-zinc-900 dark:hover:text-zinc-100">All Logs →</a>
            </div>
            <div class="divide-y divide-zinc-200 dark:divide-zinc-800 max-h-64 overflow-y-auto">
              @if (d.recentLogs?.length === 0) {
                <div class="p-4 text-xs text-zinc-500">No events recorded yet.</div>
              }
              @for (log of d.recentLogs; track $index) {
                <div class="px-4 py-2 text-xs flex items-center justify-between gap-3">
                  <div class="flex items-center gap-2 min-w-0">
                    <span class="font-mono text-[11px] text-zinc-400 shrink-0">{{ log.outcome }}</span>
                    @if (log.issueKey) {
                      <span class="px-1.5 py-0.5 rounded bg-zinc-100 dark:bg-zinc-800 font-mono text-[11px]">{{ log.issueKey }}</span>
                    }
                    <span class="truncate text-zinc-800 dark:text-zinc-200">{{ log.message }}</span>
                  </div>
                  <span class="text-[11px] font-mono text-zinc-400 shrink-0">{{ log.timestamp | date:'shortTime' }}</span>
                </div>
              }
            </div>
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
  readonly loading = signal(false);
  readonly error = signal('');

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
      this.data.set(await this.api.getOverview());
    } catch (err: any) {
      this.error.set(err?.error?.error || err?.message || 'Failed loading overview');
    } finally {
      this.loading.set(false);
    }
  }
}
