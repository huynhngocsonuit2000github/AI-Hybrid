import { Component, OnDestroy, OnInit, computed, inject, signal } from '@angular/core';
import { DatePipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { Subscription } from 'rxjs';
import { ApiService } from '../../core/api.service';
import { RealtimeService } from '../../core/realtime.service';
import {
  PrDeliveryLifecycleDto,
  ProjectConfigView,
  TICKET_STATUS_FILTER_OPTIONS,
  TaskExecutionDto,
  TicketExecutionGroup,
  filterTicketGroups,
  groupExecutionsByTicket
} from '../../core/models';
import { StatusBadgeComponent } from '../../shared/status-badge.component';
import { TicketAuditDrawerComponent } from '../../shared/ticket-audit-drawer.component';

@Component({
  selector: 'fc-executions',
  standalone: true,
  imports: [DatePipe, FormsModule, RouterLink, StatusBadgeComponent, TicketAuditDrawerComponent],
  template: `
    <div class="space-y-4">
      <div class="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 class="text-lg font-semibold">Executions</h1>
          <p class="text-xs text-zinc-500">1 row per ticket showing latest PR / execution status. Click any ticket row to view its full status audit &amp; logs.</p>
        </div>
        <div class="flex items-center gap-2">
          @if (selectedProjectId()) {
            <a [routerLink]="['/control-center/projects', selectedProjectId()]" [queryParams]="{ tab: 'executions' }"
               class="px-2.5 py-1.5 text-xs rounded border border-zinc-200 dark:border-zinc-800 hover:bg-zinc-100 dark:hover:bg-zinc-800">Open Project →</a>
          }
          <button type="button" (click)="load()" class="px-3 py-1.5 text-xs rounded border border-zinc-200 dark:border-zinc-800">Refresh</button>
        </div>
      </div>

      @if (msg()) {
        <div class="px-3.5 py-2.5 rounded text-xs border flex items-center justify-between"
             [class]="msgIsError()
               ? 'border-rose-300 dark:border-rose-900 bg-rose-50 dark:bg-rose-950/30 text-rose-800 dark:text-rose-300'
               : 'border-emerald-300 dark:border-emerald-900 bg-emerald-50 dark:bg-emerald-950/30 text-emerald-800 dark:text-emerald-300'">
          <span>{{ msg() }}</span>
          <button type="button" (click)="msg.set('')" class="text-xs opacity-60 hover:opacity-100 ml-3">✕</button>
        </div>
      }

      <div class="flex flex-wrap items-center gap-3">
        <select [ngModel]="selectedProjectId()" (ngModelChange)="selectProject($event)"
                class="px-3 py-1.5 text-xs rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900">
          <option value="">All Projects</option>
          @for (pr of projects(); track pr.project.id) {
            <option [value]="pr.project.id">{{ pr.project.name }} ({{ pr.project.projectKey }})</option>
          }
        </select>
        <input [ngModel]="search()" (ngModelChange)="search.set($event)" placeholder="Filter by ticket, worker, branch, or status..."
               class="w-72 px-3 py-1.5 text-xs rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900" />
        <select [ngModel]="statusFilter()" (ngModelChange)="statusFilter.set($event)" class="px-3 py-1.5 text-xs rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900">
          <option value="">All Statuses</option>
          @for (st of statusFilterOptions; track st) {
            <option [value]="st">{{ st }}</option>
          }
        </select>
      </div>

      <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
        <table class="w-full text-left border-collapse text-xs">
          <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-[11px]">
            <tr>
              <th class="px-4 py-2.5 font-medium">Ticket / Project</th>
              <th class="px-4 py-2.5 font-medium">Latest Status</th>
              <th class="px-4 py-2.5 font-medium">Worker / Provider</th>
              <th class="px-4 py-2.5 font-medium">PR &amp; Audit</th>
              <th class="px-4 py-2.5 font-medium">Updated</th>
              <th class="px-4 py-2.5 font-medium text-right">Actions</th>
            </tr>
          </thead>
          <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
            @for (t of filtered(); track t.key) {
              <tr class="hover:bg-zinc-50 dark:hover:bg-zinc-900/80 cursor-pointer" (click)="selected.set(t)">
                <td class="px-4 py-2.5">
                  <div class="font-mono font-medium">{{ t.issueKey }}</div>
                  <div class="text-[11px] font-mono text-zinc-500">{{ t.repositoryName || 'unmapped' }} · {{ t.branch || '-' }}</div>
                </td>
                <td class="px-4 py-2.5">
                  <div class="flex flex-wrap items-center gap-1.5">
                    @if (t.delivery?.pipelineStage; as stage) {
                      <fc-status-badge [status]="stage"></fc-status-badge>
                    }
                    <fc-status-badge [status]="t.latestStatus"></fc-status-badge>
                    @if (t.latestVerdict) {
                      <fc-status-badge [status]="t.latestVerdict"></fc-status-badge>
                    }
                  </div>
                  @if (t.delivery?.blockedReason; as blk) {
                    <div class="text-[10px] text-rose-600 dark:text-rose-400 mt-1 line-clamp-1">{{ blk }}</div>
                  }
                </td>
                <td class="px-4 py-2.5 font-mono text-[11px]">{{ t.workerName || 'Unassigned' }} / {{ t.provider }}</td>
                <td class="px-4 py-2.5 font-mono text-[11px]">
                  <div class="flex flex-wrap items-center gap-2">
                    @if (t.prUrl) {
                      <a [href]="t.prUrl" target="_blank" rel="noopener noreferrer" (click)="$event.stopPropagation()"
                         class="underline text-sky-600 dark:text-sky-400">PR #{{ t.prNumber }} ↗</a>
                    }
                    <span class="text-zinc-500">
                      {{ t.runCount }} {{ t.runCount === 1 ? 'run' : 'runs' }}@if (t.delivery; as pr) { · {{ pr.auditEvents.length }} audit }
                    </span>
                  </div>
                </td>
                <td class="px-4 py-2.5 font-mono text-[11px] text-zinc-500">{{ t.updatedAt | date:'short' }}</td>
                <td class="px-4 py-2.5 text-right space-x-1" (click)="$event.stopPropagation()">
                  @if (!t.prUrl && t.executions[0] && (t.executions[0].status === 'Failed' || t.executions[0].status === 'Recovery Required' || t.executions[0].status === 'Cancelled')) {
                    <button type="button" (click)="retry(t.executions[0])" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700">Retry</button>
                  }
                  <button type="button" (click)="selected.set(t)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">Audit</button>
                </td>
              </tr>
            } @empty {
              <tr><td colspan="6" class="px-4 py-6 text-center text-zinc-500">No tickets match filter.</td></tr>
            }
          </tbody>
        </table>
      </div>

      <fc-ticket-audit-drawer
        [ticket]="selected()"
        [reviewVerdicts]="reviewVerdicts()"
        (close)="selected.set(null)"
        (retryRun)="retry($event)">
      </fc-ticket-audit-drawer>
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
  readonly deliveries = signal<PrDeliveryLifecycleDto[]>([]);
  readonly reviewVerdicts = signal<Record<string, string>>({});
  readonly deliveryStatuses = signal<Record<string, string>>({});
  readonly selected = signal<TicketExecutionGroup | null>(null);
  readonly selectedProjectId = signal('');
  readonly search = signal('');
  readonly statusFilter = signal('');
  readonly statusFilterOptions = TICKET_STATUS_FILTER_OPTIONS;

  readonly projectTickets = computed(() => {
    const pid = this.selectedProjectId();
    const pv = pid ? this.projects().find(p => p.project.id === pid) : null;
    const prefix = pv?.project?.projectKey ? `${pv.project.projectKey.toUpperCase()}-` : '';

    const execs = this.items().filter(e =>
      !pid || e.repositoryId === pid || (pv && e.repositoryName === pv.project.name) || (prefix && e.issueKey?.toUpperCase().startsWith(prefix))
    );
    const dels = this.deliveries().filter(d =>
      !pid || d.repositoryId === pid || (pv && d.repositoryName === pv.project.name) || (prefix && d.issueKey?.toUpperCase().startsWith(prefix))
    );
    return groupExecutionsByTicket(execs, dels, this.deliveryStatuses(), this.reviewVerdicts());
  });

  readonly filtered = computed(() =>
    filterTicketGroups(this.projectTickets(), this.search(), this.statusFilter())
  );

  ngOnInit() {
    this.selectedProjectId.set(this.route.snapshot.queryParamMap.get('projectId') || '');
    this.load();
    this.sub = this.realtime.events$.subscribe(() => this.load());
  }

  ngOnDestroy() { this.sub?.unsubscribe(); }

  async load() {
    const [q, pr, dels] = await Promise.all([
      this.api.getQueue(),
      this.api.listProjects(),
      this.api.listDeliveries().catch(() => [])
    ]);
    this.items.set(q.items || []);
    this.reviewVerdicts.set(q.reviewVerdicts || {});
    this.deliveryStatuses.set(q.deliveryStatuses || {});
    this.deliveries.set(dels || []);
    this.projects.set(pr);
    const open = this.selected();
    if (open) {
      this.selected.set(this.projectTickets().find(t => t.key === open.key) || null);
    }
  }

  selectProject(id: string) {
    this.selectedProjectId.set(id);
    this.router.navigate([], { relativeTo: this.route, queryParams: { projectId: id || null }, queryParamsHandling: 'merge', replaceUrl: true });
  }

  readonly msg = signal('');
  readonly msgIsError = signal(false);

  async retry(e: TaskExecutionDto) {
    try {
      const res = await this.api.retryExecution(e.executionId);
      if (res?.retried === false) {
        this.msgIsError.set(true);
        this.msg.set(res.message || `Could not retry ${e.issueKey}.`);
      } else if (res?.retried) {
        this.msgIsError.set(false);
        this.msg.set(`Queued retry for ${e.issueKey}.`);
      }
    } catch (err: any) {
      this.msgIsError.set(true);
      this.msg.set(err?.error?.message || err?.message || `Failed to retry ${e.issueKey}.`);
    }
    await this.load();
  }
}
