import { Component, OnInit, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { ApiService } from '../../core/api.service';
import { ProjectConfigView, TaskExecutionDto } from '../../core/models';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

@Component({
  selector: 'fc-control-center-overview',
  standalone: true,
  imports: [RouterLink, StatusBadgeComponent],
  template: `
    <div class="space-y-5">
      <div class="flex items-center justify-between">
        <div>
          <h1 class="text-lg font-semibold">Control Center Overview</h1>
          <p class="text-xs text-zinc-500">Project-scoped execution orchestration, worker pools, durable queue, and Smart Scheduler leases.</p>
        </div>
        @if (queue(); as q) {
          <button type="button" (click)="toggleDispatch(!q.dispatchPaused)"
                  class="px-3 py-1.5 text-xs font-medium rounded border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">
            {{ q.dispatchPaused ? 'Resume Dispatch' : 'Pause Dispatch' }}
          </button>
        }
      </div>

      @if (queue(); as q) {
        <div class="grid grid-cols-2 md:grid-cols-4 gap-3">
          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
            <div class="text-[11px] uppercase text-zinc-500">Queued Jobs</div>
            <div class="text-2xl font-mono font-semibold mt-1">{{ q.stats.queued }}</div>
          </div>
          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
            <div class="text-[11px] uppercase text-zinc-500">Active Executions</div>
            <div class="text-2xl font-mono font-semibold mt-1 text-sky-600">{{ q.stats.active }}</div>
          </div>
          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
            <div class="text-[11px] uppercase text-zinc-500">Delivered PRs</div>
            <div class="text-2xl font-mono font-semibold mt-1 text-emerald-600">{{ q.stats.prCreated }}</div>
          </div>
          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
            <div class="text-[11px] uppercase text-zinc-500">Recovery / Failed</div>
            <div class="text-2xl font-mono font-semibold mt-1 text-amber-600">{{ q.stats.recoveryRequired }} / {{ q.stats.failed }}</div>
          </div>
        </div>

        <div class="space-y-2.5">
          <div class="flex items-center justify-between">
            <h2 class="text-xs font-semibold uppercase tracking-wider text-zinc-500">Projects ({{ projects().length }})</h2>
            <a routerLink="/control-center/projects" class="text-xs text-zinc-500 hover:text-zinc-900 dark:hover:text-zinc-100">Manage All Projects →</a>
          </div>
          <div class="grid grid-cols-1 md:grid-cols-2 gap-3 text-xs">
            @for (row of projects(); track row.project.id) {
              <a [routerLink]="['/control-center/projects', row.project.id]"
                 class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 hover:border-zinc-400 dark:hover:border-zinc-600 space-y-2.5 block">
                <div class="flex items-center justify-between gap-2">
                  <div>
                    <div class="font-semibold text-sm text-zinc-900 dark:text-zinc-100">{{ row.project.name }}</div>
                    <div class="font-mono text-[11px] text-zinc-500">Jira: {{ row.project.projectKey }} · {{ row.project.defaultBranch }}</div>
                  </div>
                  <fc-status-badge [status]="row.project.isExecutionEnabled ? 'Ready' : 'Paused'" [label]="row.project.isExecutionEnabled ? 'Enabled' : 'Disabled'"></fc-status-badge>
                </div>
                <div class="text-[11px] font-mono text-zinc-500 truncate">{{ row.project.url }}</div>
                <div class="pt-1.5 border-t border-zinc-100 dark:border-zinc-800 flex items-center justify-between font-mono text-[11px]">
                  <span>{{ projectStat(row, 'queued') }} queued · {{ projectStat(row, 'active') }} active</span>
                  <span class="text-emerald-600">{{ projectStat(row, 'pr') }} PRs / {{ projectStat(row, 'total') }} runs</span>
                </div>
              </a>
            } @empty {
              <a routerLink="/control-center/projects" class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 text-zinc-500">
                No projects configured yet. Click here to add your first project →
              </a>
            }
          </div>
        </div>
      }
    </div>
  `
})
export class ControlCenterOverviewComponent implements OnInit {
  private readonly api = inject(ApiService);
  readonly queue = signal<any>(null);
  readonly projects = signal<ProjectConfigView[]>([]);
  readonly pool = signal<any[]>([]);

  ngOnInit() { this.load(); }

  async load() {
    const [q, pr, pl] = await Promise.all([this.api.getQueue(), this.api.listProjects(), this.api.listPool()]);
    this.queue.set(q);
    this.projects.set(pr);
    this.pool.set(pl);
  }

  projectStat(row: ProjectConfigView, metric: 'queued' | 'active' | 'pr' | 'total'): number {
    const items: TaskExecutionDto[] = this.queue()?.items || [];
    const prefix = row.project.projectKey ? `${row.project.projectKey.toUpperCase()}-` : '';
    const mine = items.filter(e =>
      e.repositoryId === row.project.id ||
      (e.repositoryName && e.repositoryName === row.project.name) ||
      (prefix && e.issueKey?.toUpperCase().startsWith(prefix))
    );
    if (metric === 'queued') return mine.filter(e => e.status === 'Queued' || e.status === 'Recovery Required').length;
    if (metric === 'active') return mine.filter(e => ['Preparing', 'Coding', 'Verifying', 'Delivering'].includes(e.status)).length;
    if (metric === 'pr') return mine.filter(e => e.status === 'PR Created' || !!e.prUrl).length;
    return mine.length;
  }

  async toggleDispatch(paused: boolean) {
    await this.api.updateGeneralSettings(paused);
    await this.load();
  }
}
