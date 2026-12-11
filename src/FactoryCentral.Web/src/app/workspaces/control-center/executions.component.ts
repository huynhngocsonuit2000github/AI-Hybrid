import { Component, OnDestroy, OnInit, computed, inject, signal } from '@angular/core';
import { DatePipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { Subscription } from 'rxjs';
import { ApiService } from '../../core/api.service';
import { RealtimeService } from '../../core/realtime.service';
import { ProjectConfigView, TaskExecutionDto } from '../../core/models';
import { DetailDrawerComponent } from '../../shared/detail-drawer.component';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

@Component({
  selector: 'fc-executions',
  standalone: true,
  imports: [DatePipe, FormsModule, RouterLink, DetailDrawerComponent, StatusBadgeComponent],
  template: `
    <div class="space-y-4">
      <div class="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 class="text-lg font-semibold">Executions</h1>
          <p class="text-xs text-zinc-500">Execution lifecycle history grouped by project, worker assignments, real-time logs, and PR delivery links.</p>
        </div>
        <div class="flex items-center gap-2">
          @if (selectedProjectId()) {
            <a [routerLink]="['/control-center/projects', selectedProjectId()]" [queryParams]="{ tab: 'executions' }"
               class="px-2.5 py-1.5 text-xs rounded border border-zinc-200 dark:border-zinc-800 hover:bg-zinc-100 dark:hover:bg-zinc-800">Open Project →</a>
          }
          <button type="button" (click)="load()" class="px-3 py-1.5 text-xs rounded border border-zinc-200 dark:border-zinc-800">Refresh</button>
        </div>
      </div>

      <div class="flex flex-wrap items-center gap-3">
        <select [ngModel]="selectedProjectId()" (ngModelChange)="selectProject($event)"
                class="px-3 py-1.5 text-xs rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900">
          <option value="">All Projects</option>
          @for (pr of projects(); track pr.project.id) {
            <option [value]="pr.project.id">{{ pr.project.name }} ({{ pr.project.projectKey }})</option>
          }
        </select>
        <input [ngModel]="search()" (ngModelChange)="search.set($event)" placeholder="Filter by issue key, worker, or branch..."
               class="w-72 px-3 py-1.5 text-xs rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900" />
        <select [ngModel]="statusFilter()" (ngModelChange)="statusFilter.set($event)" class="px-3 py-1.5 text-xs rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900">
          <option value="">All Statuses</option>
          <option value="Queued">Queued</option>
          <option value="Preparing">Preparing</option>
          <option value="Coding">Coding</option>
          <option value="Verifying">Verifying</option>
          <option value="Delivering">Delivering</option>
          <option value="PR Created">PR Created</option>
          <option value="Failed">Failed</option>
          <option value="Recovery Required">Recovery Required</option>
          <option value="Cancelled">Cancelled</option>
        </select>
      </div>

      <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
        <table class="w-full text-left border-collapse text-xs">
          <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-[11px]">
            <tr>
              <th class="px-4 py-2.5 font-medium">Issue Key / Project</th>
              <th class="px-4 py-2.5 font-medium">Status / Stage</th>
              <th class="px-4 py-2.5 font-medium">Worker / Provider</th>
              <th class="px-4 py-2.5 font-medium">PR Delivery</th>
              <th class="px-4 py-2.5 font-medium">Created</th>
              <th class="px-4 py-2.5 font-medium text-right">Actions</th>
            </tr>
          </thead>
          <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
            @for (e of filtered(); track e.executionId) {
              <tr class="hover:bg-zinc-50 dark:hover:bg-zinc-900/80 cursor-pointer" (click)="selected.set(e)">
                <td class="px-4 py-2.5">
                  <div class="font-mono font-medium">{{ e.issueKey }}</div>
                  <div class="text-[11px] text-zinc-500">{{ e.repositoryName || 'unmapped' }} · {{ e.branch || '-' }}</div>
                </td>
                <td class="px-4 py-2.5"><fc-status-badge [status]="e.status"></fc-status-badge></td>
                <td class="px-4 py-2.5 font-mono text-[11px]">{{ e.workerName || 'Unassigned' }} / {{ e.provider }}</td>
                <td class="px-4 py-2.5 font-mono text-[11px]" (click)="$event.stopPropagation()">
                  @if (e.prUrl) {
                    <a [href]="e.prUrl" target="_blank" rel="noopener noreferrer" class="underline text-sky-600 dark:text-sky-400">PR #{{ e.prNumber }} ↗</a>
                  } @else {
                    <span class="text-zinc-400">-</span>
                  }
                </td>
                <td class="px-4 py-2.5 font-mono text-[11px] text-zinc-500">{{ e.createdAt | date:'short' }}</td>
                <td class="px-4 py-2.5 text-right space-x-1" (click)="$event.stopPropagation()">
                  @if (e.status === 'Failed' || e.status === 'Recovery Required' || e.status === 'Cancelled') {
                    <button type="button" (click)="retry(e)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700">Retry</button>
                  }
                </td>
              </tr>
            } @empty {
              <tr><td colspan="6" class="px-4 py-6 text-center text-zinc-500">No executions match filter.</td></tr>
            }
          </tbody>
        </table>
      </div>

      <fc-detail-drawer [open]="!!selected()" [title]="(selected()?.issueKey || '') + ' — ' + (selected()?.status || '')" subtitle="Execution Diagnostics & Logs" (close)="selected.set(null)">
        @if (selected(); as ex) {
          <div class="space-y-4 text-xs">
            <div class="grid grid-cols-2 gap-2 p-3 rounded border border-zinc-200 dark:border-zinc-800 font-mono text-[11px]">
              <div><span class="text-zinc-500">Execution ID:</span> {{ ex.executionId }}</div>
              <div><span class="text-zinc-500">Worker:</span> {{ ex.workerName || 'none' }}</div>
              <div><span class="text-zinc-500">Branch:</span> {{ ex.branch || 'none' }}</div>
              <div><span class="text-zinc-500">Stage:</span> {{ ex.stage }}</div>
            </div>
            @if (ex.errorMessage) {
              <div class="p-3 rounded border border-rose-200 dark:border-rose-900 bg-rose-50 dark:bg-rose-950/40 text-rose-700 dark:text-rose-300">
                {{ ex.errorMessage }}
              </div>
            }
            @if (ex.prUrl) {
              <div>
                <a [href]="ex.prUrl" target="_blank" rel="noopener noreferrer" class="underline text-sky-600 dark:text-sky-400 font-medium">Open GitHub Pull Request #{{ ex.prNumber }} ↗</a>
              </div>
            }
            <div>
              <div class="font-semibold mb-1.5 text-zinc-600 dark:text-zinc-400">Execution Log Output</div>
              <pre class="p-3 rounded bg-zinc-950 text-zinc-200 font-mono text-[11px] h-96 overflow-auto whitespace-pre-wrap">{{ ex.logs }}</pre>
            </div>
          </div>
        }
      </fc-detail-drawer>
    </div>
  `
})
export class ExecutionsComponent implements OnInit, OnDestroy {
  private readonly api = inject(ApiService);
  private readonly realtime = inject(RealtimeService);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private sub?: Subscription;

  readonly items = signal<TaskExecutionDto[]>([]);
  readonly projects = signal<ProjectConfigView[]>([]);
  readonly selected = signal<TaskExecutionDto | null>(null);
  readonly selectedProjectId = signal('');
  readonly search = signal('');
  readonly statusFilter = signal('');

  readonly filtered = computed(() => {
    const pid = this.selectedProjectId();
    const pv = pid ? this.projects().find(p => p.project.id === pid) : null;
    const prefix = pv?.project?.projectKey ? `${pv.project.projectKey.toUpperCase()}-` : '';
    const q = this.search().toLowerCase();
    const st = this.statusFilter();
    return this.items().filter(e =>
      (!pid || e.repositoryId === pid || (pv && e.repositoryName === pv.project.name) || (prefix && e.issueKey?.toUpperCase().startsWith(prefix))) &&
      (!st || e.status === st) &&
      (!q || e.issueKey.toLowerCase().includes(q) ||
        (e.workerName || '').toLowerCase().includes(q) ||
        (e.branch || '').toLowerCase().includes(q))
    );
  });

  ngOnInit() {
    this.selectedProjectId.set(this.route.snapshot.queryParamMap.get('projectId') || '');
    this.load();
    this.sub = this.realtime.events$.subscribe(() => this.load());
  }

  ngOnDestroy() { this.sub?.unsubscribe(); }

  async load() {
    const [q, pr] = await Promise.all([this.api.getQueue(), this.api.listProjects()]);
    this.items.set(q.items || []);
    this.projects.set(pr);
  }

  selectProject(id: string) {
    this.selectedProjectId.set(id);
    this.router.navigate([], { relativeTo: this.route, queryParams: { projectId: id || null }, queryParamsHandling: 'merge', replaceUrl: true });
  }

  async retry(e: TaskExecutionDto) {
    await this.api.retryExecution(e.executionId);
    await this.load();
  }
}
