import { Component, OnDestroy, OnInit, computed, inject, signal } from '@angular/core';
import { DatePipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { Subscription } from 'rxjs';
import { ApiService } from '../../core/api.service';
import { RealtimeService } from '../../core/realtime.service';
import {
  IncomingRequirementDto,
  JiraMappingDto,
  KnowledgeSyncOverviewDto,
  PoolWorkerView,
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

type ProjectTab = 'queue' | 'pool' | 'executions' | 'requirements' | 'config';

@Component({
  selector: 'fc-project-detail',
  standalone: true,
  imports: [DatePipe, FormsModule, RouterLink, StatusBadgeComponent, TicketAuditDrawerComponent],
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
          @if (project(); as pv) {
            <button type="button" (click)="toggleEnabled()" class="px-2.5 py-1.5 rounded border border-zinc-200 dark:border-zinc-800 hover:bg-zinc-100 dark:hover:bg-zinc-900">
              {{ pv.project.isExecutionEnabled ? 'Disable Execution' : 'Enable Execution' }}
            </button>
          }
          <button type="button" (click)="manualRefresh()" [disabled]="!!busyAction()" class="px-2.5 py-1.5 rounded border border-zinc-200 dark:border-zinc-800 hover:bg-zinc-100 dark:hover:bg-zinc-900 disabled:opacity-50">
            {{ busyAction() === 'refresh' ? 'Refreshing...' : 'Refresh' }}
          </button>
          <button type="button" (click)="deleteProject()" class="px-2.5 py-1.5 rounded border border-rose-200 dark:border-rose-900 text-rose-600 dark:text-rose-400 hover:bg-rose-50 dark:hover:bg-rose-950/50">Delete</button>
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

      @if (project(); as pv) {
        <!-- Project KPI Strip -->
        <div class="grid grid-cols-2 lg:grid-cols-5 gap-3 text-xs">
          <div class="p-3.5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
            <div class="text-[11px] uppercase text-zinc-500">Eligible Workers</div>
            <div class="text-2xl font-mono font-semibold mt-1">{{ dispatchEligibleWorkers().length }}</div>
            <div class="text-[11px] text-zinc-500 mt-0.5">Busy: {{ busyEligibleCount() }} · Free: {{ freeEligibleCount() }} · {{ unavailableEligibleCount() }} unavail · {{ pv.project.maxConcurrency <= 0 ? 'Auto' : 'max ' + pv.project.maxConcurrency }}</div>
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
            <div class="text-[11px] uppercase text-zinc-500">Pull Requests / Merged</div>
            <div class="text-2xl font-mono font-semibold mt-1 text-emerald-600">{{ projectDeliveries().length }} <span class="text-sm text-zinc-400">({{ mergedDeliveriesCount() }} merged)</span></div>
            <div class="text-[11px] text-zinc-500 mt-0.5">{{ projectExecutions().length }} execution runs · {{ failedCount() }} failed</div>
          </div>
          <div class="p-3.5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
            <div class="text-[11px] uppercase text-zinc-500">Knowledge Sync</div>
            <div class="mt-1.5">
              <fc-status-badge [status]="knowledgeSyncStatusLabel()"></fc-status-badge>
            </div>
            <div class="text-[11px] text-zinc-500 mt-1.5 truncate">
              @if (knowledgeOverview()?.lastSuccessfulSync?.completedAt; as lastSyncAt) {
                Last code sync: {{ lastSyncAt | date:'short' }}
              } @else if (knowledgeOverview()) {
                No completed code sync yet
              }
            </div>
            @if (knowledgeOverview()?.lastJiraSnapshotAt; as lastJiraSyncAt) {
              <div class="text-[11px] text-zinc-500 mt-0.5">Last Jira snapshot: {{ lastJiraSyncAt | date:'short' }}</div>
            }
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
                <span class="ml-1 font-mono text-[10px] px-1.5 py-0.5 rounded bg-zinc-100 dark:bg-zinc-800">{{ dispatchEligibleWorkers().length }}/{{ eligibleWorkers().length }}</span>
              } @else if (tab.id === 'executions') {
                <span class="ml-1 font-mono text-[10px] px-1.5 py-0.5 rounded bg-zinc-100 dark:bg-zinc-800">{{ projectTickets().length }}</span>
              } @else if (tab.id === 'requirements') {
                <span class="ml-1 font-mono text-[10px] px-1.5 py-0.5 rounded bg-zinc-100 dark:bg-zinc-800">{{ projectRequirements().length + projectPendingOnGitHub().length }}</span>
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
                    <th class="px-4 py-2.5 font-medium">Admin Scheduling</th>
                    <th class="px-4 py-2.5 font-medium">Dispatch Eligibility</th>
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
                      <td class="px-4 py-2.5 font-mono text-[11px] space-y-0.5">
                        <div>{{ p.aiSelection?.provider || 'unassigned' }} · ssh:{{ p.worker.sshStatus }}</div>
                        @if (p.worker.detail && p.worker.sshStatus !== 'connected') {
                          <div class="text-rose-600 dark:text-rose-400 font-sans break-words max-w-xs">{{ p.worker.detail }}</div>
                        }
                      </td>
                      <td class="px-4 py-2.5">
                        <fc-status-badge [status]="p.schedulingState || (p.worker.schedulingEnabled ? (p.worker.isDraining ? 'Draining' : (p.worker.isPaused ? 'Paused' : 'Enabled')) : 'Disabled')"></fc-status-badge>
                        @if (p.worker.isPaused && p.worker.pausedReason) {
                          <div class="mt-1 text-[11px] text-amber-600 dark:text-amber-400 max-w-xs break-words">{{ p.worker.pausedReason }}</div>
                        }
                      </td>
                      <td class="px-4 py-2.5">
                        <fc-status-badge [status]="p.dispatchReady ? 'Dispatch Ready' : (p.eligibilityState || 'Not Ready')"
                                         [label]="p.dispatchReady ? 'Dispatch Ready' : (p.eligibilityState || 'Not Ready')"></fc-status-badge>
                        @if (!p.dispatchReady && p.eligibilityReason) {
                          <div class="mt-1 text-[11px] text-rose-600 dark:text-rose-400 max-w-xs break-words">{{ p.eligibilityReason }}</div>
                        }
                      </td>
                      <td class="px-4 py-2.5 font-mono text-[11px]">
                        @if (p.activeExecution) {
                          <fc-status-badge [status]="p.activeExecution.status" [label]="'Busy · ' + p.activeExecution.issueKey + ' (' + p.activeExecution.status + ')'"></fc-status-badge>
                        } @else if (p.dispatchReady) {
                          <fc-status-badge status="Ready" label="Free (Idle)"></fc-status-badge>
                        } @else {
                          <span class="text-zinc-400">Excluded</span>
                        }
                      </td>
                      <td class="px-4 py-2.5 text-right space-x-1 whitespace-nowrap">
                        <button type="button" (click)="togglePauseWorker(p)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700">{{ p.worker.isPaused ? 'Resume' : 'Pause' }}</button>
                        <button type="button" (click)="toggleDrainWorker(p)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700">{{ p.worker.isDraining ? 'Undrain' : 'Drain' }}</button>
                        <button type="button" (click)="unassignWorkerFromProject(p)" class="px-2 py-1 rounded border border-rose-200 dark:border-rose-900 text-rose-600 dark:text-rose-400">Unpin</button>
                      </td>
                    </tr>
                  } @empty {
                    <tr><td colspan="7" class="px-4 py-6 text-center text-zinc-500">No eligible workers in pool for {{ pv.project.name }}.</td></tr>
                  }
                </tbody>
              </table>
            </div>
          </div>
        }

        <!-- TAB: EXECUTIONS & PRS -->
        @if (activeTab() === 'executions') {
          <div class="space-y-3 text-xs">
            <div class="flex flex-wrap items-center justify-between gap-3">
              <div class="flex items-center gap-3">
                <input [ngModel]="execSearch()" (ngModelChange)="execSearch.set($event)" placeholder="Filter ticket, worker, branch, or status..."
                       class="w-72 px-3 py-1.5 rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900" />
                <select [ngModel]="execStatus()" (ngModelChange)="execStatus.set($event)" class="px-3 py-1.5 rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900">
                  <option value="">All Statuses</option>
                  @for (st of statusFilterOptions; track st) {
                    <option [value]="st">{{ st }}</option>
                  }
                </select>
              </div>
              <span class="text-[11px] text-zinc-500">1 row per ticket (latest status). Click a row to view full status audit &amp; run history.</span>
            </div>

            <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
              <table class="w-full text-left border-collapse text-xs">
                <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-[11px]">
                  <tr>
                    <th class="px-4 py-2.5 font-medium">Ticket / Branch</th>
                    <th class="px-4 py-2.5 font-medium">Latest Status</th>
                    <th class="px-4 py-2.5 font-medium">Worker / Provider</th>
                    <th class="px-4 py-2.5 font-medium">PR &amp; Audit</th>
                    <th class="px-4 py-2.5 font-medium">Updated</th>
                    <th class="px-4 py-2.5 font-medium text-right">Actions</th>
                  </tr>
                </thead>
                <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
                  @for (t of filteredTickets(); track t.key) {
                    <tr class="hover:bg-zinc-50 dark:hover:bg-zinc-900/80 cursor-pointer" (click)="selectedTicket.set(t)">
                      <td class="px-4 py-2.5">
                        <div class="font-mono font-medium">{{ t.issueKey }}</div>
                        <div class="text-[11px] font-mono text-zinc-500">{{ t.branch || '-' }}</div>
                      </td>
                      <td class="px-4 py-2.5">
                        <div class="flex flex-wrap items-center gap-1.5">
                          <fc-status-badge [status]="t.latestStatus"></fc-status-badge>
                          @if (t.latestVerdict) {
                            <fc-status-badge [status]="t.latestVerdict"></fc-status-badge>
                          }
                        </div>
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
                        <button type="button" (click)="selectedTicket.set(t)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">Audit</button>
                      </td>
                    </tr>
                  } @empty {
                    <tr><td colspan="6" class="px-4 py-6 text-center text-zinc-500">No tickets or executions recorded for {{ pv.project.name }}.</td></tr>
                  }
                </tbody>
              </table>
            </div>
          </div>
        }

        <!-- TAB: CONFIGURATION & JIRA MAPPING -->
        @if (activeTab() === 'config') {
          <div class="grid grid-cols-1 lg:grid-cols-2 gap-4 text-sm">
            <form (ngSubmit)="saveConfig()" class="p-5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-4">
              <div class="text-xs font-semibold uppercase tracking-wider text-zinc-500">Repository & Execution Settings</div>
              <div class="grid grid-cols-2 gap-3">
                <div>
                  <label class="block text-xs font-medium mb-1">Project Name</label>
                  <input name="n" [(ngModel)]="form.name" required class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
                </div>
                <div>
                  <label class="block text-xs font-medium mb-1">Jira Project Key</label>
                  <input name="pk" [(ngModel)]="form.projectKey" required class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono uppercase text-xs" />
                </div>
              </div>
              <div>
                <label class="block text-xs font-medium mb-1">GitHub URL</label>
                <input name="url" [(ngModel)]="form.url" required class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono text-xs" />
              </div>
              <div class="grid grid-cols-3 gap-3">
                <div>
                  <label class="block text-xs font-medium mb-1">Default Branch</label>
                  <input name="br" [(ngModel)]="form.defaultBranch" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono text-xs" />
                </div>
                <div>
                  <label class="block text-xs font-medium mb-1">Preferred Provider</label>
                  <select name="pp" [(ngModel)]="form.preferredProvider" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-900 text-xs">
                    <option value="">Any</option>
                    <option value="agy">agy</option>
                    <option value="codex">codex</option>
                  </select>
                </div>
                <div>
                  <label class="block text-xs font-medium mb-1">Max Concurrency (0 = Auto)</label>
                  <input name="mc" type="number" min="0" max="32" [(ngModel)]="form.maxConcurrency" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
                </div>
              </div>
              <div class="grid grid-cols-2 gap-3">
                <div>
                  <label class="block text-xs font-medium mb-1">GitHub Credential</label>
                  <select name="cred" [(ngModel)]="form.credentialId" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-900 text-xs">
                    <option [ngValue]="null">None (public read)</option>
                    @for (c of credentials(); track c.id) {
                      <option [value]="c.id">{{ c.name }} ({{ c.username }})</option>
                    }
                  </select>
                </div>
                <div>
                  <label class="block text-xs font-medium mb-1">Access Mode</label>
                  <select name="am" [(ngModel)]="form.accessMode" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-900 text-xs">
                    <option value="public">public</option>
                    <option value="authenticated_read">authenticated_read</option>
                    <option value="authenticated_read_write">authenticated_read_write</option>
                  </select>
                </div>
              </div>
              <label class="flex items-center gap-2 pt-1 text-xs">
                <input type="checkbox" name="en" [(ngModel)]="form.isExecutionEnabled" /> Execution Enabled
              </label>
              <div class="pt-2 flex justify-end">
                <button type="submit" class="px-4 py-2 text-xs rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900 font-medium">Save Project Settings</button>
              </div>
            </form>

            <form (ngSubmit)="saveJiraMapping()" class="p-5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-4">
              <div class="flex items-center justify-between">
                <div class="text-xs font-semibold uppercase tracking-wider text-zinc-500">Requirement → Jira Mapping</div>
                @if (jiraMapping()) {
                  <fc-status-badge [status]="jiraMapping()?.validatedAtUtc ? 'Valid' : 'Pending'" [label]="jiraMapping()?.validationDetail || 'Not validated'"></fc-status-badge>
                }
              </div>
              <div class="grid grid-cols-2 gap-3">
                <div>
                  <label class="block text-xs font-medium mb-1">Requirement Project ID</label>
                  <input name="jmpid" [(ngModel)]="mappingForm.projectId" required placeholder="entertainment" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono text-xs" />
                </div>
                <div>
                  <label class="block text-xs font-medium mb-1">Jira Project Key</label>
                  <input name="jmjk" [(ngModel)]="mappingForm.jiraProjectKey" required placeholder="ENT" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono uppercase text-xs" />
                </div>
              </div>
              <div class="grid grid-cols-2 gap-3">
                <div>
                  <label class="block text-xs font-medium mb-1">Feature Issue Type</label>
                  <input name="jmtt" [(ngModel)]="mappingForm.taskIssueType" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent text-xs" />
                </div>
                <div>
                  <label class="block text-xs font-medium mb-1">Dependency Link Type</label>
                  <input name="jmdl" [(ngModel)]="mappingForm.dependencyLinkType" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent text-xs" />
                </div>
              </div>
              <div class="grid grid-cols-2 gap-3">
                <div>
                  <label class="block text-xs font-medium mb-1">Initial Non-Executable Status</label>
                  <input name="jmis" [(ngModel)]="mappingForm.initialStatus" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent text-xs" />
                </div>
                <div>
                  <label class="block text-xs font-medium mb-1">Correlation Field ID (Optional)</label>
                  <input name="jmcf" [(ngModel)]="mappingForm.correlationFieldId" placeholder="customfield_10042" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono text-xs" />
                </div>
              </div>
              <label class="flex items-center gap-2 text-xs">
                <input type="checkbox" name="jmcpe" [(ngModel)]="mappingForm.createParentEpic" /> Create Parent Epic per Requirement (unchecked = 1 feature = 1 ticket)
              </label>
              @if (jiraMapping(); as jm) {
                <div class="px-3 py-2 rounded bg-zinc-50 dark:bg-zinc-900 border border-zinc-200 dark:border-zinc-800 text-xs text-zinc-600 dark:text-zinc-400 flex flex-wrap items-center justify-between gap-2">
                  <span>
                    Policy: <code class="text-zinc-900 dark:text-zinc-100">{{ jm.taskIssueType }}</code> {{ jm.createParentEpic ? ('(+ ' + jm.epicIssueType + ')') : '(1 feature = 1 ticket)' }} ·
                    Gate: Initial <code>{{ jm.initialStatus }}</code> · Excluded <code>{{ jm.readyForAiLabel }}</code>
                  </span>
                  <button type="button" (click)="deleteJiraMapping(jm.id)" class="text-rose-600 dark:text-rose-400 hover:underline">Delete Mapping</button>
                </div>
              }
              <div class="pt-2 flex justify-end gap-2">
                <button type="submit" class="px-4 py-2 text-xs rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900 font-medium">Save Jira Mapping</button>
              </div>
            </form>
          </div>
        }

        <!-- TAB: REQUIREMENTS -->
        @if (activeTab() === 'requirements') {
          <div class="space-y-4 text-xs">
            <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 flex flex-wrap items-center justify-between gap-3">
              <div>
                <h2 class="text-sm font-semibold">Project Requirements & Knowledge Sync ({{ projectSlug() }})</h2>
                <p class="text-zinc-500 mt-0.5">Unified approved requirements, Dry Run review fingerprint gate, and <code>docs/project-links/{{ projectSlug() }}.json</code> metadata sync.</p>
              </div>
              <div class="flex flex-wrap items-center gap-2">
                <a [routerLink]="['/requirements']" [queryParams]="{ projectId: projectSlug() }"
                   class="px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">
                  Dry Run Preview ↗
                </a>
                <button type="button" (click)="syncProjectRequirements(true)" [disabled]="!!busyAction()" class="px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800 disabled:opacity-50">
                  {{ busyAction() === 'dry-run' ? 'Running Dry Run...' : 'Dry Run' }}
                </button>
                <button type="button" (click)="syncProjectRequirements(false)" [disabled]="!!busyAction()" class="px-3 py-1.5 rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900 font-medium disabled:opacity-50">
                  {{ busyAction() === 'sync' ? 'Syncing...' : 'Sync Now' }}
                </button>
              </div>
            </div>

            <!-- Version Lineage & Reconciliation Status Summary -->
            @if (projectVersionSummary(); as vs) {
              <div class="grid grid-cols-2 lg:grid-cols-5 gap-3">
                <div class="p-3 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
                  <div class="text-[11px] uppercase text-zinc-500">Latest Discovered</div>
                  <div class="text-lg font-mono font-semibold mt-0.5">v{{ vs.latestDiscoveredVersion }}</div>
                </div>
                <div class="p-3 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
                  <div class="text-[11px] uppercase text-zinc-500">Latest Approved</div>
                  <div class="text-lg font-mono font-semibold mt-0.5">{{ vs.latestApprovedVersion ? ('v' + vs.latestApprovedVersion) : '—' }}</div>
                </div>
                <div class="p-3 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
                  <div class="text-[11px] uppercase text-zinc-500">Applied Version</div>
                  <div class="text-lg font-mono font-semibold mt-0.5 text-emerald-600">{{ vs.appliedVersion ? ('v' + vs.appliedVersion) : '—' }}</div>
                </div>
                <div class="p-3 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
                  <div class="text-[11px] uppercase text-zinc-500">Reconciliation</div>
                  <div class="mt-1"><fc-status-badge [status]="vs.reconciliationStatus"></fc-status-badge></div>
                </div>
                <div class="p-3 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
                  <div class="text-[11px] uppercase text-zinc-500">Repo Baseline</div>
                  <div class="text-sm font-mono font-semibold mt-1">{{ vs.baselineClassification }}</div>
                </div>
              </div>
            }

            <!-- Approved Requirements (Synced + Pending on GitHub) -->
            <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-x-auto bg-white dark:bg-zinc-900/60">
              <div class="px-4 py-2.5 border-b border-zinc-200 dark:border-zinc-800 bg-zinc-50 dark:bg-zinc-900 flex flex-wrap items-center justify-between gap-2">
                <span class="font-semibold text-zinc-600 dark:text-zinc-300">
                  Approved Requirements ({{ projectRequirements().length }})
                </span>
                <div class="flex items-center gap-2">
                  <fc-status-badge [status]="projectPendingOnGitHub().length > 0 ? 'Pending' : 'Valid'"
                                   [label]="projectPendingOnGitHub().length + ' waiting on GitHub'"></fc-status-badge>
                  <fc-status-badge status="Synced" [label]="projectCompletedCount() + ' synced'"></fc-status-badge>
                </div>
              </div>
              <table class="w-full text-left border-collapse">
                <thead class="border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-[11px]">
                  <tr>
                    <th class="px-4 py-2.5 font-medium">Requirement</th>
                    <th class="px-4 py-2.5 font-medium">Provenance / Target Pin</th>
                    <th class="px-4 py-2.5 font-medium">Status</th>
                    <th class="px-4 py-2.5 font-medium">Tasks</th>
                    <th class="px-4 py-2.5 font-medium text-right">Actions</th>
                  </tr>
                </thead>
                <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
                  @for (gh of projectPendingOnGitHub(); track gh.gitHubPath) {
                    <tr class="bg-amber-50/40 dark:bg-amber-950/10 hover:bg-amber-50/70 dark:hover:bg-amber-950/20">
                      <td class="px-4 py-2.5">
                        <div class="font-medium text-amber-900 dark:text-amber-200">New Approved File on GitHub</div>
                        <div class="font-mono text-[11px] text-zinc-500">{{ gh.requirementId }} · v{{ gh.version }}</div>
                      </td>
                      <td class="px-4 py-2.5">
                        <a [href]="gh.gitHubBlobUrl" target="_blank" rel="noopener noreferrer" class="underline text-sky-600 dark:text-sky-400 font-mono text-[11px]">GitHub File ↗</a>
                      </td>
                      <td class="px-4 py-2.5"><fc-status-badge status="Ready for Review" label="Waiting on GitHub"></fc-status-badge></td>
                      <td class="px-4 py-2.5 font-mono text-zinc-400">-</td>
                      <td class="px-4 py-2.5 text-right font-mono text-zinc-400">Run Dry Run</td>
                    </tr>
                  }
                  @for (r of projectRequirements(); track r.id) {
                    <tr class="hover:bg-zinc-50 dark:hover:bg-zinc-900/80">
                      <td class="px-4 py-2.5">
                        <div class="font-medium">{{ r.title }}</div>
                        <div class="font-mono text-[11px] text-zinc-500">{{ r.requirementId }} · v{{ r.version }} · {{ r.schemaVersion }}</div>
                      </td>
                      <td class="px-4 py-2.5 space-y-1">
                        <fc-status-badge [status]="r.provenanceVerified ? 'Ok' : 'Rejected'" [label]="r.publicationPrNumber ? ('PR #' + r.publicationPrNumber) : (r.publisherIdentity || 'Unverified')"></fc-status-badge>
                        @if (r.resolvedSourceRepository || r.sourceRepository) {
                          <div class="font-mono text-[11px] text-zinc-500">{{ r.resolvedSourceRepository || r.sourceRepository }}&#64;{{ (r.resolvedSourceCommit || r.sourceCommit || '').slice(0, 8) }}</div>
                        }
                      </td>
                      <td class="px-4 py-2.5">
                        <div class="flex flex-wrap items-center gap-1.5">
                          <fc-status-badge [status]="r.unifiedStatus || r.processingState" [label]="r.unifiedStatus || r.processingState"></fc-status-badge>
                          @if (r.reviewedDryRunFingerprint && r.unifiedStatus === 'Ready to Sync') {
                            <span class="text-[10px] font-mono text-emerald-600 dark:text-emerald-400">reviewed</span>
                          }
                        </div>
                      </td>
                      <td class="px-4 py-2.5 font-mono">{{ r.taskCount }}</td>
                      <td class="px-4 py-2.5 text-right space-x-1.5 whitespace-nowrap">
                        <a [routerLink]="['/requirements']" [queryParams]="{ projectId: projectSlug(), dryRunReq: r.requirementId }"
                           class="inline-block px-2.5 py-1 rounded border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">
                          Dry Run ↗
                        </a>
                        <button type="button" (click)="syncOneRequirement(r)"
                                [disabled]="!!busyAction() || !canSyncProjectReq(r)"
                                class="px-2.5 py-1 rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900 disabled:opacity-35">
                          Sync
                        </button>
                      </td>
                    </tr>
                  }
                  @if (projectPendingOnGitHub().length === 0 && projectRequirements().length === 0) {
                    <tr><td colspan="5" class="px-4 py-5 text-center text-zinc-500">No approved requirements found on GitHub or locally for {{ projectSlug() }} yet.</td></tr>
                  }
                </tbody>
              </table>
            </div>

            <!-- Requirement & Reconciliation Audit History -->
            @if (projectReqEvents().length > 0) {
              <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
                <div class="px-4 py-2 border-b border-zinc-200 dark:border-zinc-800 bg-zinc-50 dark:bg-zinc-900 font-semibold text-zinc-600 dark:text-zinc-300">
                  Requirement Audit History ({{ projectReqEvents().length }})
                </div>
                <div class="max-h-60 overflow-y-auto divide-y divide-zinc-200 dark:divide-zinc-800">
                  @for (ev of projectReqEvents(); track ev.id) {
                    <div class="px-4 py-2 flex flex-wrap items-center justify-between gap-2 text-[11px]">
                      <div class="flex flex-wrap items-center gap-2">
                        <span class="font-mono text-zinc-400">v{{ ev.requirementVersion }}</span>
                        <span class="font-mono font-medium">{{ ev.eventType }}</span>
                        <fc-status-badge [status]="ev.state === 'Succeeded' ? 'Completed' : ev.state"></fc-status-badge>
                        <span class="text-zinc-700 dark:text-zinc-300">{{ ev.message }}</span>
                      </div>
                      <span class="font-mono text-zinc-400">{{ ev.createdAtUtc | date:'short' }}</span>
                    </div>
                  }
                </div>
              </div>
            }

            <!-- Knowledge Metadata & Jira Sync-Back Outbox for this Project -->
            @if (projectMetadataOutbox(); as ob) {
              <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-3">
                <div class="flex flex-wrap items-center justify-between gap-3">
                  <div class="space-y-1">
                    <div class="flex items-center gap-2 font-mono">
                      <span class="font-semibold">Public Knowledge Metadata: {{ ob.targetPath }}</span>
                      <fc-status-badge [status]="ob.state === 'Published' ? 'Ok' : (ob.state === 'Conflict' ? 'Failed' : 'Pending')" [label]="ob.state + ' · rev ' + ob.revision"></fc-status-badge>
                      @if (ob.pullRequestUrl) {
                        <a [href]="ob.pullRequestUrl" target="_blank" rel="noopener noreferrer" class="underline text-sky-600 dark:text-sky-400">PR #{{ ob.pullRequestNumber }} ↗</a>
                      }
                    </div>
                    @if (ob.lastError) {
                      <div class="text-rose-600 dark:text-rose-400 font-mono">{{ ob.lastError }}</div>
                    }
                  </div>
                  @if (ob.state !== 'Published') {
                    <button type="button" (click)="syncMetadata()" [disabled]="busyAction() === 'metadata'" class="px-3 py-1.5 rounded border border-amber-300 text-amber-800 dark:text-amber-200 hover:bg-amber-50 dark:hover:bg-amber-950/30 disabled:opacity-50">
                      {{ busyAction() === 'metadata' ? 'Retrying...' : 'Retry Sync' }}
                    </button>
                  } @else {
                    <span class="text-[11px] text-zinc-500 font-mono">Auto-synced on Jira Sync</span>
                  }
                </div>
                @for (js of projectJiraSyncOutbox(); track js.id) {
                  <div class="pt-2 border-t border-zinc-200 dark:border-zinc-800 flex flex-wrap items-center justify-between gap-2 font-mono text-[11px]">
                    <div class="flex flex-wrap items-center gap-2">
                      <span class="text-zinc-500">Atlas Jira Sync-Back:</span>
                      <span>{{ js.targetPath }}</span>
                      <fc-status-badge [status]="js.state === 'Published' ? 'Ok' : (js.state === 'Conflict' ? 'Failed' : 'Pending')"
                                       [label]="js.state + ' · ' + js.provisioningState + ' (' + js.mappedTaskCount + ' tasks, ' + js.verifiedLinkCount + ' links) · rev ' + js.revision"></fc-status-badge>
                      @if (js.pullRequestUrl) {
                        <a [href]="js.pullRequestUrl" target="_blank" rel="noopener noreferrer" class="underline text-sky-600 dark:text-sky-400">PR #{{ js.pullRequestNumber }} ↗</a>
                      }
                    </div>
                    @if (js.lastError) {
                      <span class="text-rose-600 dark:text-rose-400">{{ js.lastError }}</span>
                    }
                    @if (js.state !== 'Published') {
                      <button type="button" (click)="syncMetadata()" [disabled]="busyAction() === 'metadata'" class="px-2.5 py-1 rounded border border-amber-300 text-amber-800 dark:text-amber-200 hover:bg-amber-50 dark:hover:bg-amber-950/30 disabled:opacity-50">
                        {{ busyAction() === 'metadata' ? 'Retrying...' : 'Retry Sync' }}
                      </button>
                    }
                  </div>
                }
              </div>
            }
          </div>
        }
      }

      <fc-ticket-audit-drawer
        [ticket]="selectedTicket()"
        [reviewVerdicts]="reviewVerdicts()"
        (close)="selectedTicket.set(null)"
        (retryRun)="retry($event)">
      </fc-ticket-audit-drawer>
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
  readonly jiraMappings = signal<JiraMappingDto[]>([]);
  readonly jiraMapping = signal<JiraMappingDto | null>(null);
  readonly incomingReqs = signal<IncomingRequirementDto[]>([]);
  readonly reqOverview = signal<any>(null);
  readonly projectReqEvents = signal<any[]>([]);
  readonly approvedOnGitHub = signal<any[]>([]);
  readonly metadataOutbox = signal<any[]>([]);
  readonly jiraSyncOutbox = signal<any[]>([]);
  readonly msg = signal('');
  readonly msgIsError = signal(false);
  readonly busyAction = signal<string | null>(null);
  private loadingInFlight = false;
  readonly execSearch = signal('');
  readonly execStatus = signal('');
  readonly statusFilterOptions = TICKET_STATUS_FILTER_OPTIONS;
  assignWorkerId = '';
  form: any = {};
  mappingForm: any = { projectId: '', jiraProjectKey: '', epicIssueType: 'Epic', taskIssueType: 'Task', dependencyLinkType: 'Blocks', initialStatus: 'To Do', readyForAiLabel: 'ready-for-ai', correlationFieldId: '', createParentEpic: false, isActive: true };

  readonly tabs: { id: ProjectTab; label: string }[] = [
    { id: 'executions', label: 'Executions & PRs' },
    { id: 'queue', label: 'Execution Queue' },
    { id: 'pool', label: 'Assigned Workers' },
    { id: 'requirements', label: 'Requirements' },
    { id: 'config', label: 'Project Settings & Jira Mapping' }
  ];

  readonly project = computed(() =>
    this.allProjects().find(p => p.project.id === this.projectId()) || null
  );

  readonly projectSlug = computed(() => {
    const pv = this.project();
    return (pv?.project?.knowledgeProjectId || pv?.project?.name || '').trim().toLowerCase();
  });

  readonly projectRequirements = computed(() => {
    const slug = this.projectSlug();
    if (!slug) return [];
    return this.incomingReqs().filter(r => r.projectId.toLowerCase() === slug);
  });

  readonly projectPendingOnGitHub = computed(() => {
    const slug = this.projectSlug();
    if (!slug) return [];
    return this.approvedOnGitHub().filter(x =>
      x.projectId.toLowerCase() === slug && !x.syncedLocally);
  });

  readonly projectCompletedCount = computed(() =>
    this.projectRequirements().filter(r => (r.unifiedStatus || r.processingState) === 'Synced' || r.processingState === 'Completed').length
  );

  readonly projectMetadataOutbox = computed(() => {
    const slug = this.projectSlug();
    if (!slug) return null;
    return this.metadataOutbox().find(o => o.projectId.toLowerCase() === slug) || null;
  });

  readonly projectJiraSyncOutbox = computed(() => {
    const slug = this.projectSlug();
    if (!slug) return [];
    return this.jiraSyncOutbox().filter(o => o.projectId.toLowerCase() === slug);
  });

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

  readonly dispatchEligibleWorkers = computed(() =>
    this.eligibleWorkers().filter(p => p.dispatchReady)
  );

  readonly unavailableEligibleCount = computed(() =>
    Math.max(0, this.eligibleWorkers().length - this.dispatchEligibleWorkers().length)
  );

  readonly busyEligibleCount = computed(() =>
    this.eligibleWorkers().filter(p => !!p.activeExecution).length
  );

  readonly freeEligibleCount = computed(() =>
    this.eligibleWorkers().filter(p => p.dispatchReady && !p.activeExecution).length
  );

  readonly projectVersionSummary = computed(() => {
    const slug = this.projectSlug();
    if (!slug) return null;
    const summary = (this.reqOverview()?.projectSummaries || [])
      .find((s: any) => (s.projectId || '').toLowerCase() === slug);
    if (summary) return summary;
    const list = this.projectRequirements();
    if (list.length === 0) return null;
    const versions = list.map(r => r.version);
    const applied = list.filter(r => r.processingState === 'Completed' && !r.supersededByVersion).sort((a, b) => b.version - a.version)[0];
    return {
      projectId: slug,
      latestDiscoveredVersion: Math.max(...versions),
      latestApprovedVersion: Math.max(...versions),
      appliedVersion: applied?.version ?? null,
      reconciliationStatus: applied ? 'Reconciled' : 'Pending Reconciliation',
      baselineClassification: 'UNKNOWN'
    };
  });

  readonly explicitlyAssignedWorkers = computed(() => {
    const id = this.projectId();
    return this.pool().filter(p => p.projectIds.includes(id));
  });

  readonly unassignedPoolWorkers = computed(() => {
    const id = this.projectId();
    return this.pool().filter(p => !p.projectIds.includes(id));
  });

  readonly projectDeliveries = signal<PrDeliveryLifecycleDto[]>([]);
  readonly selectedTicket = signal<TicketExecutionGroup | null>(null);
  readonly reviewVerdicts = signal<Record<string, string>>({});
  readonly deliveryStatuses = signal<Record<string, string>>({});
  readonly knowledgeOverview = signal<KnowledgeSyncOverviewDto | null>(null);

  readonly knowledgeSyncStatusLabel = computed(() => {
    const ov = this.knowledgeOverview();
    if (!ov) return 'Unknown';
    if (ov.pendingCount + ov.processingCount + ov.retryScheduledCount + ov.unsyncedMergedCount > 0)
      return 'Synchronizing';
    if (ov.failedCount > 0)
      return 'Sync failed';
    if (ov.jiraSnapshotsFailedCount > 0)
      return 'Jira snapshot blocked';
    if (ov.jiraSnapshotsPendingCount > 0)
      return 'Jira snapshot pending';
    return ov.completedCount > 0 ? 'Up to date' : 'No sync history';
  });

  readonly mergedDeliveriesCount = computed(() =>
    this.projectDeliveries().filter(d => d.prStatus === 'Merged').length
  );

  readonly projectTickets = computed(() =>
    groupExecutionsByTicket(
      this.projectExecutions(),
      this.projectDeliveries(),
      this.deliveryStatuses(),
      this.reviewVerdicts()
    )
  );

  readonly filteredTickets = computed(() =>
    filterTicketGroups(this.projectTickets(), this.execSearch(), this.execStatus())
  );

  ngOnInit() {
    this.routeSub = this.route.paramMap.subscribe(params => {
      const id = params.get('id') || '';
      const tab = (this.route.snapshot.queryParamMap.get('tab') as ProjectTab) || 'executions';
      this.projectId.set(id);
      this.activeTab.set(this.tabs.some(t => t.id === tab) ? tab : 'executions');
      this.load();
    });
    this.rtSub = this.realtime.events$.subscribe(ev => {
      if (/^(executions|queue|projects|pool|requirements|workers|knowledgeSync)/.test(ev.name)) {
        this.load(false);
      }
    });
  }

  ngOnDestroy() {
    this.routeSub?.unsubscribe();
    this.rtSub?.unsubscribe();
  }

  async manualRefresh() {
    this.busyAction.set('refresh');
    this.msgIsError.set(false);
    try {
      await this.load(true);
      this.msg.set('Refreshed project status and GitHub/Jira discovery.');
    } catch (err: any) {
      this.msgIsError.set(true);
      this.msg.set(err?.error?.error || err?.message || 'Refresh failed.');
    } finally {
      this.busyAction.set(null);
    }
  }

  async load(refreshGitHub = false) {
    if (this.loadingInFlight && !refreshGitHub) return;
    this.loadingInFlight = true;
    try {
      const [pr, pl, q, dels, creds, maps, reqs, reqOv, onb] = await Promise.all([
        this.api.listProjects(),
        this.api.listPool(),
        this.api.getQueue(),
        this.api.listDeliveries(this.projectId()).catch(() => []),
        this.api.listCredentials(),
        this.api.listJiraMappings(),
        this.api.listIncomingRequirements().catch(() => []),
        this.api.getRequirementOverview(false).catch(() => null),
        this.api.discoverOnboarding(refreshGitHub).catch(() => null)
      ]);
      this.allProjects.set(pr);
      this.pool.set(pl);
      this.queueData.set(q);
      this.projectDeliveries.set(dels || []);
      this.reviewVerdicts.set(q?.reviewVerdicts || {});
      this.deliveryStatuses.set(q?.deliveryStatuses || {});
      const openTicket = this.selectedTicket();
      if (openTicket) {
        const refreshed = this.projectTickets().find(t => t.key === openTicket.key) || null;
        this.selectedTicket.set(refreshed);
      }
      this.credentials.set(creds);
      this.jiraMappings.set(maps);
      this.incomingReqs.set(reqs);
      this.reqOverview.set(reqOv);
      this.approvedOnGitHub.set(onb?.approvedOnGitHub || []);
      this.metadataOutbox.set(onb?.metadataOutbox || []);
      this.jiraSyncOutbox.set(onb?.jiraSyncOutbox || []);
      const current = pr.find(x => x.project.id === this.projectId());
      if (current) {
        this.form = { ...current.project };
        const slug = (current.project.knowledgeProjectId || current.project.name).toLowerCase();
        this.api.listRequirementEvents(30, slug)
          .then(evs => this.projectReqEvents.set(evs || []))
          .catch(() => this.projectReqEvents.set([]));
        const matchedMap = maps.find(m =>
          m.projectId.toLowerCase() === slug ||
          m.jiraProjectKey.toUpperCase() === current.project.projectKey.toUpperCase()
        ) || null;
        this.jiraMapping.set(matchedMap);
        this.mappingForm = matchedMap
          ? { ...matchedMap }
          : { projectId: slug, jiraProjectKey: current.project.projectKey, epicIssueType: 'Epic', taskIssueType: 'Task', dependencyLinkType: 'Blocks', initialStatus: 'To Do', readyForAiLabel: 'ready-for-ai', correlationFieldId: '', createParentEpic: false, isActive: true };
        this.api.getKnowledgeSyncOverview(slug, 1)
          .then(ov => this.knowledgeOverview.set(ov))
          .catch(() => this.knowledgeOverview.set(null));
      }
      const unpinned = this.unassignedPoolWorkers();
      if (!this.assignWorkerId && unpinned.length > 0) this.assignWorkerId = unpinned[0].worker.workerId;
    } finally {
      this.loadingInFlight = false;
    }
  }

  async deleteJiraMapping(id: string) {
    if (!confirm('Delete Jira provisioning mapping for this project?')) return;
    await this.api.deleteJiraMapping(id);
    this.msg.set('Deleted Jira project mapping.');
    await this.load();
  }

  async saveJiraMapping() {
    const currentMap = this.jiraMapping();
    const saved = await this.api.saveJiraMapping(currentMap?.id || null, this.mappingForm);
    try {
      const res = await this.api.validateJiraMapping(saved.id);
      this.msg.set(`Saved Jira mapping · ${res?.detail || 'validated'}`);
    } catch (err: any) {
      this.msg.set(`Saved Jira mapping · Jira verify skipped: ${err?.error?.error || err?.message || 'not configured'}`);
    }
    await this.load();
  }

  async validateJiraMapping(id: string) {
    const res = await this.api.validateJiraMapping(id);
    this.msg.set(res.detail);
    await this.load();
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

  async deleteProject() {
    const pv = this.project();
    if (!pv) return;
    if (!confirm(`Delete project '${pv.project.name}' (${pv.project.projectKey || 'no key'}) and all related Jira mappings, executions, queue items, and requirement sync records?`)) return;
    try {
      await this.api.deleteProject(this.projectId());
      this.router.navigate(['/control-center/projects']);
    } catch (err: any) {
      this.msg.set(err?.error?.error || err?.message || 'Failed to delete project.');
    }
  }

  async saveConfig() {
    try {
      await this.api.updateProject(this.projectId(), this.form);
      const parts = ['Saved project settings'];
      const slug = (this.form.name || '').trim().toLowerCase();
      const jiraKey = (this.form.projectKey || '').trim().toUpperCase();

      if (slug && jiraKey) {
        try {
          const currentMap = this.jiraMapping();
          const payload = { ...this.mappingForm, projectId: this.mappingForm.projectId || slug, jiraProjectKey: jiraKey, isActive: true };
          const savedMap = await this.api.saveJiraMapping(currentMap?.id || null, payload);
          const jRes = await this.api.validateJiraMapping(savedMap.id);
          parts.push(`Jira: ${jRes?.detail || jiraKey}`);
        } catch (err: any) {
          parts.push(`Jira: ${err?.error?.error || err?.message || 'verify skipped'}`);
        }
      }

      try {
        const gRes = await this.api.verifyProject(this.projectId());
        parts.push(`GitHub: ${gRes?.detail || 'verified'}`);
      } catch (err: any) {
        parts.push(`GitHub: ${err?.error?.error || err?.message || 'verify failed'}`);
      }

      this.msg.set(parts.join(' · '));
      await this.load();
    } catch (err: any) {
      this.msg.set(err?.error?.error || err?.message || 'Failed to save project settings.');
    }
  }

  async assignWorkerToProject() {
    const pw = this.pool().find(x => x.worker.workerId === this.assignWorkerId);
    if (!pw) return;
    const next = Array.from(new Set([...pw.projectIds, this.projectId()]));
    await this.api.configurePoolWorker(pw.worker.workerId, { projectIds: next });

    const pv = this.project();
    const eligibleAfter = this.eligibleWorkers().some(w => w.worker.workerId === pw.worker.workerId)
      ? this.eligibleWorkers().length
      : this.eligibleWorkers().length + 1;
    let extra = '';
    if (pv && pv.project.maxConcurrency > 0 && pv.project.maxConcurrency < eligibleAfter) {
      const targetConc = Math.min(eligibleAfter, 16);
      await this.api.updateProject(pv.project.id, { ...pv.project, maxConcurrency: targetConc });
      extra = ` (maxConcurrency bumped to ${targetConc})`;
    }

    this.msg.set(`Pinned worker '${pw.worker.displayName}' to ${pv?.project?.name}${extra}.`);
    this.assignWorkerId = '';
    await this.load();
  }

  async unassignWorkerFromProject(pw: PoolWorkerView) {
    const pid = this.projectId();
    const projName = this.project()?.project?.name || 'this project';
    const otherIds = this.allProjects().map(x => x.project.id).filter(id => id !== pid);

    if (pw.projectIds.length === 0) {
      if (otherIds.length > 0) {
        await this.api.configurePoolWorker(pw.worker.workerId, { projectIds: otherIds });
        this.msg.set(`Unpinned '${pw.worker.displayName}' from ${projName} (scoped to other projects).`);
      } else {
        await this.api.configurePoolWorker(pw.worker.workerId, {
          isPaused: true,
          pausedReason: `Unpinned from ${projName}`
        });
        this.msg.set(`Paused '${pw.worker.displayName}' after unpinning from ${projName} (only project in pool).`);
      }
    } else {
      const next = pw.projectIds.filter(id => id !== pid);
      if (next.length > 0) {
        await this.api.configurePoolWorker(pw.worker.workerId, { projectIds: next });
        this.msg.set(`Unpinned '${pw.worker.displayName}' from ${projName}.`);
      } else {
        await this.api.configurePoolWorker(pw.worker.workerId, {
          projectIds: [],
          isPaused: true,
          pausedReason: `Unpinned from ${projName}`
        });
        this.msg.set(`Unpinned '${pw.worker.displayName}' from ${projName} and paused (no remaining pinned projects).`);
      }
    }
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

  canSyncProjectReq(r: IncomingRequirementDto): boolean {
    const st = r.unifiedStatus || r.processingState;
    if (st === 'Synced' || st === 'Completed' || st === 'Awaiting Onboarding' || st === 'Blocked') return false;
    return !!r.reviewedDryRunFingerprint && st === 'Ready to Sync';
  }

  async syncOneRequirement(r: IncomingRequirementDto) {
    this.busyAction.set('sync');
    this.msgIsError.set(false);
    try {
      const res = await this.api.syncIncomingRequirement(r.id);
      this.msgIsError.set(!res.success);
      const summary = `Sync (${r.requirementId}) complete: created ${res.createdCount ?? 0}, already provisioned ${res.alreadyProvisionedCount ?? 0}, reconciled ${res.reconciledCount ?? 0}, failed ${res.failedCount ?? 0}`;
      const detailMsg = (res.messages || []).join(' | ');
      this.msg.set(detailMsg ? `${summary} · ${detailMsg}` : summary);
      await this.load(true);
    } catch (err: any) {
      this.msgIsError.set(true);
      this.msg.set(err?.error?.error || err?.message || 'Requirement sync failed.');
    } finally {
      this.busyAction.set(null);
    }
  }

  async syncProjectRequirements(validateOnly: boolean) {
    const slug = this.projectSlug();
    if (!slug) return;
    this.busyAction.set(validateOnly ? 'dry-run' : 'sync');
    this.msgIsError.set(false);
    try {
      const res = await this.api.triggerRequirementSync(validateOnly, slug);
      this.msgIsError.set(!res.success);
      const summary = validateOnly
        ? `Dry Run (${slug}) complete: scanned ${res.filesScanned}, validated ${res.validatedCount}, planned tickets ${res.plannedJiraTicketsCount ?? 0}`
        : `Sync (${slug}) complete: created ${res.createdCount ?? 0}, already provisioned ${res.alreadyProvisionedCount ?? 0}, reconciled ${res.reconciledCount ?? 0}, failed ${res.failedCount ?? 0}`;
      const detailMsg = (res.messages || []).join(' | ');
      this.msg.set(detailMsg ? `${summary} · ${detailMsg}` : summary);
      await this.load(true);
    } catch (err: any) {
      this.msgIsError.set(true);
      this.msg.set(err?.error?.error || err?.message || 'Requirement sync failed.');
    } finally {
      this.busyAction.set(null);
    }
  }

  async syncMetadata() {
    const slug = this.projectSlug();
    if (!slug) return;
    this.busyAction.set('metadata');
    this.msgIsError.set(false);
    try {
      const res = await this.api.syncProjectMetadata(slug);
      this.msgIsError.set(!res.success);
      this.msg.set(`Metadata Sync (${slug}): ${res.state} · ${res.detail}`);
      await this.load(true);
    } catch (err: any) {
      this.msgIsError.set(true);
      this.msg.set(err?.error?.error || err?.message || 'Metadata sync failed.');
    } finally {
      this.busyAction.set(null);
    }
  }
}
