import { Component, OnDestroy, OnInit, computed, inject, signal } from '@angular/core';
import { DatePipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { Subscription } from 'rxjs';
import { ApiService } from '../../core/api.service';
import { RealtimeService } from '../../core/realtime.service';
import { ProjectConfigView, TaskExecutionDto } from '../../core/models';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

@Component({
  selector: 'fc-execution-queue',
  standalone: true,
  imports: [DatePipe, FormsModule, RouterLink, StatusBadgeComponent],
  template: `
    <div class="space-y-4">
      <div class="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 class="text-lg font-semibold">Execution Queue</h1>
          <p class="text-xs text-zinc-500">Durable priority queue scoped by project with Smart Scheduler dispatch diagnostics.</p>
        </div>
        <div class="flex flex-wrap items-center gap-2">
          <select [ngModel]="selectedProjectId()" (ngModelChange)="selectProject($event)"
                  class="px-2.5 py-1.5 text-xs rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900">
            <option value="">All Projects</option>
            @for (pr of projects(); track pr.project.id) {
              <option [value]="pr.project.id">{{ pr.project.name }} ({{ pr.project.projectKey }})</option>
            }
          </select>
          @if (selectedProjectId()) {
            <a [routerLink]="['/control-center/projects', selectedProjectId()]" [queryParams]="{ tab: 'queue' }"
               class="px-2.5 py-1.5 text-xs rounded border border-zinc-200 dark:border-zinc-800 hover:bg-zinc-100 dark:hover:bg-zinc-800">Open Project →</a>
          }
          @if (queue(); as q) {
            <button type="button" (click)="toggleDispatch(!q.dispatchPaused)"
                    class="px-3 py-1.5 text-xs rounded border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">
              {{ q.dispatchPaused ? 'Resume Queue Dispatch' : 'Pause Queue Dispatch' }}
            </button>
          }
        </div>
      </div>

      @if (queue(); as q) {
        <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
          <table class="w-full text-left border-collapse text-xs">
            <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-[11px]">
              <tr>
                <th class="px-4 py-2.5 font-medium">Issue / Type</th>
                <th class="px-4 py-2.5 font-medium">Project / Provider</th>
                <th class="px-4 py-2.5 font-medium">Priority</th>
                <th class="px-4 py-2.5 font-medium">Scheduler Diagnostics</th>
                <th class="px-4 py-2.5 font-medium text-right">Actions</th>
              </tr>
            </thead>
            <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
              @for (job of filteredJobs(); track job.executionId) {
                <tr>
                  <td class="px-4 py-2.5">
                    <div class="font-mono font-medium">{{ job.issueKey }}</div>
                    <div class="text-[11px] text-zinc-500">{{ job.executionType }} · queued {{ job.createdAt | date:'shortTime' }}</div>
                  </td>
                  <td class="px-4 py-2.5 font-mono text-[11px]">{{ job.repositoryName || '-' }} / {{ job.provider }}</td>
                  <td class="px-4 py-2.5 font-mono">{{ job.priority ?? 100 }}</td>
                  <td class="px-4 py-2.5">
                    @if (q.schedulerDiagnostics?.[job.executionId]; as diag) {
                      <div class="flex flex-wrap items-center gap-1.5">
                        <fc-status-badge [status]="diag.state || (diag.dispatchable ? 'Ready for Dispatch' : 'No Eligible Worker')"
                                         [label]="diag.state === 'Ready for Dispatch' && diag.selectedWorker ? ('Ready: ' + diag.selectedWorker) : (diag.state || 'Deferred')"></fc-status-badge>
                        @if (diag.requirementVersion) {
                          <span class="px-1.5 py-0.5 rounded font-mono text-[10px] border border-zinc-200 dark:border-zinc-700 bg-zinc-50 dark:bg-zinc-900">req v{{ diag.requirementVersion }}</span>
                        }
                        @if (diag.baselineClassification) {
                          <span class="px-1.5 py-0.5 rounded font-mono text-[10px] border border-zinc-200 dark:border-zinc-700 bg-zinc-50 dark:bg-zinc-900">{{ diag.baselineClassification }}</span>
                        }
                        @if (diag.rootBlockingIssue) {
                          <span class="px-1.5 py-0.5 rounded font-mono text-[10px] bg-rose-50 dark:bg-rose-950/40 text-rose-700 dark:text-rose-300 border border-rose-200 dark:border-rose-900">Root blocker: {{ diag.rootBlockingIssue }}</span>
                        }
                      </div>
                      @if (diag.reason || job.dispatchBlockedReason) {
                        <div class="text-[11px] text-zinc-600 dark:text-zinc-300 mt-1">{{ diag.reason || job.dispatchBlockedReason }}</div>
                      }
                      @if (diag.recoveryActionReason && !diag.dispatchable) {
                        <div class="text-[11px] text-zinc-500 mt-0.5">Recovery: {{ diag.recoveryActionReason }}</div>
                      }
                    } @else {
                      <span class="text-zinc-400">{{ job.dispatchBlockedReason || 'Pending evaluation' }}</span>
                    }
                  </td>
                  <td class="px-4 py-2.5 text-right space-x-1 whitespace-nowrap">
                    <button type="button" (click)="boost(job)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700">Boost Priority</button>
                    <button type="button" (click)="cancel(job)" class="px-2 py-1 rounded border border-rose-200 dark:border-rose-900 text-rose-600 dark:text-rose-400">Cancel</button>
                  </td>
                </tr>
              } @empty {
                <tr><td colspan="5" class="px-4 py-6 text-center text-zinc-500">Execution queue is empty for the selected project filter.</td></tr>
              }
            </tbody>
          </table>
        </div>
      }
    </div>
  `
})
export class ExecutionQueueComponent implements OnInit, OnDestroy {
  private readonly api = inject(ApiService);
  private readonly realtime = inject(RealtimeService);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private sub?: Subscription;

  readonly queue = signal<any>(null);
  readonly projects = signal<ProjectConfigView[]>([]);
  readonly selectedProjectId = signal('');

  readonly filteredJobs = computed(() => {
    const items: TaskExecutionDto[] = this.queue()?.items || [];
    const queued = items.filter(i => i.status === 'Queued' || i.status === 'Recovery Required');
    const pid = this.selectedProjectId();
    if (!pid) return queued;
    const pv = this.projects().find(p => p.project.id === pid);
    const prefix = pv?.project?.projectKey ? `${pv.project.projectKey.toUpperCase()}-` : '';
    return queued.filter(e =>
      e.repositoryId === pid ||
      (pv && e.repositoryName === pv.project.name) ||
      (prefix && e.issueKey?.toUpperCase().startsWith(prefix))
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
    this.queue.set(q);
    this.projects.set(pr);
  }

  selectProject(id: string) {
    this.selectedProjectId.set(id);
    this.router.navigate([], { relativeTo: this.route, queryParams: { projectId: id || null }, queryParamsHandling: 'merge', replaceUrl: true });
  }

  async toggleDispatch(paused: boolean) {
    await this.api.updateGeneralSettings(paused);
    await this.load();
  }

  async boost(job: TaskExecutionDto) {
    await this.api.setJobPriority(job.executionId, Math.max(1, (job.priority ?? 100) - 25));
    await this.load();
  }

  async cancel(job: TaskExecutionDto) {
    await this.api.cancelExecution(job.executionId);
    await this.load();
  }
}
