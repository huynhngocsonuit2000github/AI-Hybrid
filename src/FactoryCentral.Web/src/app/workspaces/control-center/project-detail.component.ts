import { Component, OnDestroy, OnInit, computed, inject, signal } from '@angular/core';
import { DatePipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { Subscription } from 'rxjs';
import { ApiService } from '../../core/api.service';
import { RealtimeService } from '../../core/realtime.service';
import { PoolWorkerView, ProjectConfigView, TaskExecutionDto } from '../../core/models';
import { DetailDrawerComponent } from '../../shared/detail-drawer.component';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

type ProjectTab = 'queue' | 'pool' | 'executions' | 'config';

@Component({
  selector: 'fc-project-detail',
  standalone: true,
  imports: [DatePipe, FormsModule, RouterLink, DetailDrawerComponent, StatusBadgeComponent],
  template: `
    <div class="space-y-5">
      <!-- Top Breadcrumb & Switcher -->
      <div class="flex flex-wrap items-start justify-between gap-4">
        <div class="space-y-1">
          <div class="flex items-center gap-2 text-xs text-zinc-500">
            <a routerLink="/control-center/projects" class="hover:text-zinc-900 dark:hover:text-zinc-100">← Projects</a>
            <span>/</span>
            <span class="font-mono">{{ project()?.project?.projectKey || projectId() }}</span>
          </div>
          @if (project(); as pv) {
            <div class="flex flex-wrap items-center gap-2.5">
              <h1 class="text-xl font-semibold tracking-tight">{{ pv.project.name }}</h1>
              <span class="px-2 py-0.5 text-[11px] font-mono rounded border border-zinc-200 dark:border-zinc-800 bg-zinc-100 dark:bg-zinc-900">{{ pv.project.projectKey }}</span>
              <fc-status-badge [status]="pv.project.isExecutionEnabled ? 'Ready' : 'Paused'"
                               [label]="pv.project.isExecutionEnabled ? 'Execution Enabled' : 'Execution Disabled'">
              </fc-status-badge>
            </div>
            <p class="text-xs text-zinc-500 font-mono">
              {{ pv.project.url }} · branch {{ pv.project.defaultBranch }} · {{ pv.project.workspaceStrategy }} · provider {{ pv.project.preferredProvider || 'any' }}
            </p>
          }
        </div>

        <div class="flex flex-wrap items-center gap-2 text-xs">
          @if (allProjects().length > 1) {
            <select [ngModel]="projectId()" (ngModelChange)="switchProject($event)"
                    class="px-2.5 py-1.5 rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900">
              @for (pr of allProjects(); track pr.project.id) {
                <option [value]="pr.project.id">{{ pr.project.name }} ({{ pr.project.projectKey }})</option>
              }
            </select>
          }
          <button type="button" (click)="verifyGitHub()" class="px-2.5 py-1.5 rounded border border-zinc-200 dark:border-zinc-800 hover:bg-zinc-100 dark:hover:bg-zinc-900">Verify GitHub</button>
          @if (project(); as pv) {
            <button type="button" (click)="toggleEnabled()" class="px-2.5 py-1.5 rounded border border-zinc-200 dark:border-zinc-800 hover:bg-zinc-100 dark:hover:bg-zinc-900">
              {{ pv.project.isExecutionEnabled ? 'Disable Execution' : 'Enable Execution' }}
            </button>
          }
          <button type="button" (click)="load()" class="px-2.5 py-1.5 rounded border border-zinc-200 dark:border-zinc-800 hover:bg-zinc-100 dark:hover:bg-zinc-900">Refresh</button>
        </div>
      </div>

      @if (msg()) {
        <div class="px-3.5 py-2 rounded text-xs border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900 flex items-center justify-between">
          <span>{{ msg() }}</span>
          <button type="button" (click)="msg.set('')" class="text-zinc-400 hover:text-zinc-700">✕</button>
        </div>
      }

      @if (project(); as pv) {
        <!-- Project KPI Strip -->
        <div class="grid grid-cols-2 lg:grid-cols-4 gap-3 text-xs">
          <div class="p-3.5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
            <div class="text-[11px] uppercase text-zinc-500">Eligible Workers</div>
            <div class="text-2xl font-mono font-semibold mt-1">{{ eligibleWorkers().length }}</div>
            <div class="text-[11px] text-zinc-500 mt-0.5">{{ explicitlyAssignedWorkers().length }} pinned · max {{ pv.project.maxConcurrency }} concurrent</div>
          </div>
          <div class="p-3.5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
            <div class="text-[11px] uppercase text-zinc-500">Queued Jobs</div>
            <div class="text-2xl font-mono font-semibold mt-1">{{ queuedJobs().length }}</div>
            <div class="text-[11px] text-zinc-500 mt-0.5">{{ queueData()?.dispatchPaused ? 'Global dispatch paused' : 'Scheduler active' }}</div>
          </div>
          <div class="p-3.5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
            <div class="text-[11px] uppercase text-zinc-500">Active Executions</div>
            <div class="text-2xl font-mono font-semibold mt-1 text-sky-600">{{ activeJobs().length }}</div>
            <div class="text-[11px] text-zinc-500 mt-0.5">Preparing / Coding / Delivering</div>
          </div>
          <div class="p-3.5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
            <div class="text-[11px] uppercase text-zinc-500">Delivered PRs / Total</div>
            <div class="text-2xl font-mono font-semibold mt-1 text-emerald-600">{{ deliveredCount() }} <span class="text-sm text-zinc-400">/ {{ projectExecutions().length }}</span></div>
            <div class="text-[11px] text-zinc-500 mt-0.5">{{ failedCount() }} failed or recovery required</div>
          </div>
        </div>

        <!-- Tabs -->
        <div class="border-b border-zinc-200 dark:border-zinc-800 flex flex-wrap gap-1">
          @for (tab of tabs; track tab.id) {
            <button type="button" (click)="selectTab(tab.id)"
                    class="px-3.5 py-2 text-xs font-medium border-b-2 transition-colors -mb-px"
                    [class]="activeTab() === tab.id
                      ? 'border-zinc-900 dark:border-zinc-100 text-zinc-900 dark:text-zinc-100'
                      : 'border-transparent text-zinc-500 hover:text-zinc-800 dark:hover:text-zinc-300'">
              {{ tab.label }}
              @if (tab.id === 'queue') {
                <span class="ml-1 font-mono text-[10px] px-1.5 py-0.5 rounded bg-zinc-100 dark:bg-zinc-800">{{ queuedJobs().length }}</span>
              } @else if (tab.id === 'pool') {
                <span class="ml-1 font-mono text-[10px] px-1.5 py-0.5 rounded bg-zinc-100 dark:bg-zinc-800">{{ eligibleWorkers().length }}</span>
              } @else if (tab.id === 'executions') {
                <span class="ml-1 font-mono text-[10px] px-1.5 py-0.5 rounded bg-zinc-100 dark:bg-zinc-800">{{ projectExecutions().length }}</span>
              }
            </button>
          }
        </div>

        <!-- TAB: QUEUE -->
        @if (activeTab() === 'queue') {
          <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
            <table class="w-full text-left border-collapse text-xs">
              <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-[11px]">
                <tr>
                  <th class="px-4 py-2.5 font-medium">Issue / Type</th>
                  <th class="px-4 py-2.5 font-medium">Provider</th>
                  <th class="px-4 py-2.5 font-medium">Priority</th>
                  <th class="px-4 py-2.5 font-medium">Scheduler Diagnostics</th>
                  <th class="px-4 py-2.5 font-medium text-right">Actions</th>
                </tr>
              </thead>
              <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
                @for (job of queuedJobs(); track job.executionId) {
                  <tr>
                    <td class="px-4 py-2.5">
                      <div class="font-mono font-medium">{{ job.issueKey }}</div>
                      <div class="text-[11px] text-zinc-500">{{ job.executionType }} · queued {{ job.createdAt | date:'short' }}</div>
                    </td>
                    <td class="px-4 py-2.5 font-mono text-[11px]">{{ job.provider }}</td>
                    <td class="px-4 py-2.5 font-mono">{{ job.priority ?? 100 }}</td>
                    <td class="px-4 py-2.5">
                      @if (queueData()?.schedulerDiagnostics?.[job.executionId]; as diag) {
                        <fc-status-badge [status]="diag.dispatchable ? 'Ready' : 'Blocked'"
                                         [label]="diag.dispatchable ? ('Ready: ' + diag.selectedWorker) : 'Deferred'"></fc-status-badge>
                        <div class="text-[11px] text-zinc-500 mt-1">{{ diag.reason || job.dispatchBlockedReason }}</div>
                      } @else {
                        <span class="text-zinc-400">{{ job.dispatchBlockedReason || 'Pending evaluation' }}</span>
                      }
                    </td>
                    <td class="px-4 py-2.5 text-right space-x-1 whitespace-nowrap">
                      <button type="button" (click)="boost(job)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700">Boost</button>
                      <button type="button" (click)="cancel(job)" class="px-2 py-1 rounded border border-rose-200 dark:border-rose-900 text-rose-600 dark:text-rose-400">Cancel</button>
                    </td>
                  </tr>
                } @empty {
                  <tr><td colspan="5" class="px-4 py-6 text-center text-zinc-500">No queued jobs for {{ pv.project.name }}.</td></tr>
                }
              </tbody>
            </table>
          </div>
        }

        <!-- TAB: WORKER POOL -->
        @if (activeTab() === 'pool') {
          <div class="space-y-3 text-xs">
            <div class="flex flex-wrap items-center justify-between gap-3">
              <div class="text-zinc-500">Workers pinned to {{ pv.project.name }} plus shared pool workers with no project restrictions.</div>
              @if (unassignedPoolWorkers().length > 0) {
                <div class="flex items-center gap-2">
                  <select [(ngModel)]="assignWorkerId" class="px-2.5 py-1.5 rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900">
                    @for (pw of unassignedPoolWorkers(); track pw.worker.workerId) {
                      <option [value]="pw.worker.workerId">{{ pw.worker.displayName }} ({{ pw.aiSelection?.provider || 'any' }})</option>
                    }
                  </select>
                  <button type="button" (click)="assignWorkerToProject()" class="px-3 py-1.5 rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900 font-medium">+ Pin Worker to Project</button>
                </div>
              }
            </div>

            <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
              <table class="w-full text-left border-collapse text-xs">
                <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-[11px]">
                  <tr>
                    <th class="px-4 py-2.5 font-medium">Worker</th>
                    <th class="px-4 py-2.5 font-medium">Scope</th>
                    <th class="px-4 py-2.5 font-medium">Provider & SSH</th>
                    <th class="px-4 py-2.5 font-medium">Scheduling State</th>
                    <th class="px-4 py-2.5 font-medium">Current Execution</th>
                    <th class="px-4 py-2.5 font-medium text-right">Actions</th>
                  </tr>
                </thead>
                <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
                  @for (p of eligibleWorkers(); track p.worker.workerId) {
                    <tr>
                      <td class="px-4 py-2.5">
                        <a [routerLink]="['/workers/instances', p.worker.workerId]" class="font-medium hover:underline">{{ p.worker.displayName }}</a>
                        <div class="text-[11px] font-mono text-zinc-500">priority={{ p.worker.priority }}</div>
                      </td>
                      <td class="px-4 py-2.5 font-mono text-[11px]">
                        {{ p.projectIds.length === 0 ? 'Shared (All Projects)' : 'Pinned (' + p.projectIds.length + ' proj)' }}
                      </td>
                      <td class="px-4 py-2.5 font-mono text-[11px]">
                        {{ p.aiSelection?.provider || 'unassigned' }} · {{ p.worker.sshStatus }}
                      </td>
                      <td class="px-4 py-2.5">
                        @if (!p.worker.schedulingEnabled) {
                          <fc-status-badge status="Stopped" label="Disabled"></fc-status-badge>
                        } @else if (p.worker.isDraining) {
                          <fc-status-badge status="Draining"></fc-status-badge>
                        } @else if (p.worker.isPaused) {
                          <fc-status-badge status="Paused"></fc-status-badge>
                        } @else {
                          <fc-status-badge status="Ready" label="Eligible"></fc-status-badge>
                        }
                      </td>
                      <td class="px-4 py-2.5 font-mono text-[11px]">
                        {{ p.activeExecution ? (p.activeExecution.issueKey + ' (' + p.activeExecution.status + ')') : 'Idle' }}
                      </td>
                      <td class="px-4 py-2.5 text-right space-x-1 whitespace-nowrap">
                        <button type="button" (click)="togglePauseWorker(p)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700">{{ p.worker.isPaused ? 'Resume' : 'Pause' }}</button>
                        <button type="button" (click)="toggleDrainWorker(p)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700">{{ p.worker.isDraining ? 'Undrain' : 'Drain' }}</button>
                        @if (p.projectIds.includes(projectId())) {
                          <button type="button" (click)="unassignWorkerFromProject(p)" class="px-2 py-1 rounded border border-rose-200 dark:border-rose-900 text-rose-600 dark:text-rose-400">Unpin</button>
                        }
                      </td>
                    </tr>
                  } @empty {
                    <tr><td colspan="6" class="px-4 py-6 text-center text-zinc-500">No eligible workers in pool for {{ pv.project.name }}.</td></tr>
                  }
                </tbody>
              </table>
            </div>
          </div>
        }

        <!-- TAB: EXECUTIONS & PRS -->
        @if (activeTab() === 'executions') {
          <div class="space-y-3 text-xs">
            <div class="flex items-center gap-3">
              <input [ngModel]="execSearch()" (ngModelChange)="execSearch.set($event)" placeholder="Filter issue key, worker, or branch..."
                     class="w-72 px-3 py-1.5 rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900" />
              <select [ngModel]="execStatus()" (ngModelChange)="execStatus.set($event)" class="px-3 py-1.5 rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900">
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
                    <th class="px-4 py-2.5 font-medium">Issue Key / Branch</th>
                    <th class="px-4 py-2.5 font-medium">Status</th>
                    <th class="px-4 py-2.5 font-medium">Worker / Provider</th>
                    <th class="px-4 py-2.5 font-medium">PR Delivery</th>
                    <th class="px-4 py-2.5 font-medium">Created</th>
                    <th class="px-4 py-2.5 font-medium text-right">Actions</th>
                  </tr>
                </thead>
                <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
                  @for (e of filteredExecutions(); track e.executionId) {
                    <tr class="hover:bg-zinc-50 dark:hover:bg-zinc-900/80 cursor-pointer" (click)="selectedExec.set(e)">
                      <td class="px-4 py-2.5">
                        <div class="font-mono font-medium">{{ e.issueKey }}</div>
                        <div class="text-[11px] text-zinc-500">{{ e.executionType }} · {{ e.branch || '-' }}</div>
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
                    <tr><td colspan="6" class="px-4 py-6 text-center text-zinc-500">No executions recorded for {{ pv.project.name }}.</td></tr>
                  }
                </tbody>
              </table>
            </div>
          </div>
        }

        <!-- TAB: CONFIGURATION -->
        @if (activeTab() === 'config') {
          <form (ngSubmit)="saveConfig()" class="p-5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-4 text-xs max-w-2xl">
            <div class="grid grid-cols-2 gap-3">
              <div>
                <label class="block font-medium mb-1">Project Name</label>
                <input name="n" [(ngModel)]="form.name" required class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
              </div>
              <div>
                <label class="block font-medium mb-1">Jira Project Key</label>
                <input name="pk" [(ngModel)]="form.projectKey" required class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono uppercase" />
              </div>
            </div>
            <div>
              <label class="block font-medium mb-1">GitHub URL</label>
              <input name="url" [(ngModel)]="form.url" required class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" />
            </div>
            <div class="grid grid-cols-3 gap-3">
              <div>
                <label class="block font-medium mb-1">Default Branch</label>
                <input name="br" [(ngModel)]="form.defaultBranch" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" />
              </div>
              <div>
                <label class="block font-medium mb-1">Preferred Provider</label>
                <select name="pp" [(ngModel)]="form.preferredProvider" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-900">
                  <option value="">Any</option>
                  <option value="agy">agy</option>
                  <option value="codex">codex</option>
                </select>
              </div>
              <div>
                <label class="block font-medium mb-1">Max Concurrency</label>
                <input name="mc" type="number" min="1" max="16" [(ngModel)]="form.maxConcurrency" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
              </div>
            </div>
            <div class="grid grid-cols-2 gap-3">
              <div>
                <label class="block font-medium mb-1">GitHub Credential</label>
                <select name="cred" [(ngModel)]="form.credentialId" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-900">
                  <option [ngValue]="null">None (public read)</option>
                  @for (c of credentials(); track c.id) {
                    <option [value]="c.id">{{ c.name }} ({{ c.username }})</option>
                  }
                </select>
              </div>
              <div>
                <label class="block font-medium mb-1">Access Mode</label>
                <select name="am" [(ngModel)]="form.accessMode" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-900">
                  <option value="public">public</option>
                  <option value="authenticated_read">authenticated_read</option>
                  <option value="authenticated_read_write">authenticated_read_write</option>
                </select>
              </div>
            </div>
            <label class="flex items-center gap-2 pt-1">
              <input type="checkbox" name="en" [(ngModel)]="form.isExecutionEnabled" /> Execution Enabled
            </label>
            <div class="pt-2 flex justify-end">
              <button type="submit" class="px-4 py-1.5 rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900 font-medium">Save Project Settings</button>
            </div>
          </form>
        }
      }

      <fc-detail-drawer [open]="!!selectedExec()" [title]="(selectedExec()?.issueKey || '') + ' — ' + (selectedExec()?.status || '')" subtitle="Execution Diagnostics & Logs" (close)="selectedExec.set(null)">
        @if (selectedExec(); as ex) {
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
export class ProjectDetailComponent implements OnInit, OnDestroy {
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly api = inject(ApiService);
  private readonly realtime = inject(RealtimeService);

  private routeSub?: Subscription;
  private rtSub?: Subscription;

  readonly projectId = signal('');
  readonly activeTab = signal<ProjectTab>('executions');
  readonly allProjects = signal<ProjectConfigView[]>([]);
  readonly pool = signal<PoolWorkerView[]>([]);
  readonly queueData = signal<any>(null);
  readonly credentials = signal<any[]>([]);
  readonly selectedExec = signal<TaskExecutionDto | null>(null);
  readonly msg = signal('');
  readonly execSearch = signal('');
  readonly execStatus = signal('');
  assignWorkerId = '';
  form: any = {};

  readonly tabs: { id: ProjectTab; label: string }[] = [
    { id: 'executions', label: 'Executions & PRs' },
    { id: 'queue', label: 'Execution Queue' },
    { id: 'pool', label: 'Assigned Workers' },
    { id: 'config', label: 'Project Settings' }
  ];

  readonly project = computed(() =>
    this.allProjects().find(p => p.project.id === this.projectId()) || null
  );

  readonly projectExecutions = computed<TaskExecutionDto[]>(() => {
    const pv = this.project();
    const items: TaskExecutionDto[] = this.queueData()?.items || [];
    if (!pv) return [];
    const prefix = pv.project.projectKey ? `${pv.project.projectKey.toUpperCase()}-` : '';
    return items.filter(e =>
      e.repositoryId === pv.project.id ||
      (e.repositoryName && e.repositoryName === pv.project.name) ||
      (prefix && e.issueKey?.toUpperCase().startsWith(prefix))
    );
  });

  readonly queuedJobs = computed(() =>
    this.projectExecutions().filter(e => e.status === 'Queued' || e.status === 'Recovery Required')
  );

  readonly activeJobs = computed(() =>
    this.projectExecutions().filter(e => ['Preparing', 'Coding', 'Verifying', 'Delivering'].includes(e.status))
  );

  readonly deliveredCount = computed(() =>
    this.projectExecutions().filter(e => e.status === 'PR Created' || e.prUrl).length
  );

  readonly failedCount = computed(() =>
    this.projectExecutions().filter(e => e.status === 'Failed' || e.status === 'Recovery Required').length
  );

  readonly eligibleWorkers = computed(() => {
    const id = this.projectId();
    return this.pool().filter(p => p.projectIds.length === 0 || p.projectIds.includes(id));
  });

  readonly explicitlyAssignedWorkers = computed(() => {
    const id = this.projectId();
    return this.pool().filter(p => p.projectIds.includes(id));
  });

  readonly unassignedPoolWorkers = computed(() => {
    const id = this.projectId();
    return this.pool().filter(p => !p.projectIds.includes(id));
  });

  readonly filteredExecutions = computed(() => {
    const q = this.execSearch().toLowerCase();
    const st = this.execStatus();
    return this.projectExecutions().filter(e =>
      (!st || e.status === st) &&
      (!q || e.issueKey.toLowerCase().includes(q) ||
        (e.workerName || '').toLowerCase().includes(q) ||
        (e.branch || '').toLowerCase().includes(q))
    );
  });

  ngOnInit() {
    this.routeSub = this.route.paramMap.subscribe(params => {
      const id = params.get('id') || '';
      const tab = (this.route.snapshot.queryParamMap.get('tab') as ProjectTab) || 'executions';
      this.projectId.set(id);
      this.activeTab.set(this.tabs.some(t => t.id === tab) ? tab : 'executions');
      this.load();
    });
    this.rtSub = this.realtime.events$.subscribe(() => this.load());
  }

  ngOnDestroy() {
    this.routeSub?.unsubscribe();
    this.rtSub?.unsubscribe();
  }

  async load() {
    const [pr, pl, q, creds] = await Promise.all([
      this.api.listProjects(),
      this.api.listPool(),
      this.api.getQueue(),
      this.api.listCredentials()
    ]);
    this.allProjects.set(pr);
    this.pool.set(pl);
    this.queueData.set(q);
    this.credentials.set(creds);
    const current = pr.find(x => x.project.id === this.projectId());
    if (current) this.form = { ...current.project };
    const unpinned = this.unassignedPoolWorkers();
    if (!this.assignWorkerId && unpinned.length > 0) this.assignWorkerId = unpinned[0].worker.workerId;
  }

  switchProject(id: string) {
    this.router.navigate(['/control-center/projects', id], { queryParams: { tab: this.activeTab() } });
  }

  selectTab(tab: ProjectTab) {
    this.activeTab.set(tab);
    this.router.navigate([], { relativeTo: this.route, queryParams: { tab }, queryParamsHandling: 'merge', replaceUrl: true });
  }

  async verifyGitHub() {
    const res = await this.api.verifyProject(this.projectId());
    this.msg.set(res.detail);
    await this.load();
  }

  async toggleEnabled() {
    const pv = this.project();
    if (!pv) return;
    await this.api.updateProject(pv.project.id, { ...pv.project, isExecutionEnabled: !pv.project.isExecutionEnabled });
    this.msg.set(`Execution ${!pv.project.isExecutionEnabled ? 'enabled' : 'disabled'} for ${pv.project.name}.`);
    await this.load();
  }

  async saveConfig() {
    await this.api.updateProject(this.projectId(), this.form);
    this.msg.set('Saved project settings.');
    await this.load();
  }

  async assignWorkerToProject() {
    const pw = this.pool().find(x => x.worker.workerId === this.assignWorkerId);
    if (!pw) return;
    const next = Array.from(new Set([...pw.projectIds, this.projectId()]));
    await this.api.configurePoolWorker(pw.worker.workerId, { projectIds: next });
    this.msg.set(`Pinned worker '${pw.worker.displayName}' to ${this.project()?.project?.name}.`);
    this.assignWorkerId = '';
    await this.load();
  }

  async unassignWorkerFromProject(pw: PoolWorkerView) {
    const next = pw.projectIds.filter(id => id !== this.projectId());
    await this.api.configurePoolWorker(pw.worker.workerId, { projectIds: next });
    this.msg.set(`Unpinned '${pw.worker.displayName}' from this project.`);
    await this.load();
  }

  async togglePauseWorker(pw: PoolWorkerView) {
    await this.api.configurePoolWorker(pw.worker.workerId, { isPaused: !pw.worker.isPaused });
    await this.load();
  }

  async toggleDrainWorker(pw: PoolWorkerView) {
    await this.api.configurePoolWorker(pw.worker.workerId, { isDraining: !pw.worker.isDraining });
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

  async retry(e: TaskExecutionDto) {
    await this.api.retryExecution(e.executionId);
    await this.load();
  }
}
