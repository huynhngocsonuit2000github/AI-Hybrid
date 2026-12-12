import { Component, OnDestroy, OnInit, computed, inject, signal } from '@angular/core';
import { DatePipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { Subscription } from 'rxjs';
import { ApiService } from '../../core/api.service';
import { RealtimeService } from '../../core/realtime.service';
import { IncomingRequirementDto } from '../../core/models';
import { DetailDrawerComponent } from '../../shared/detail-drawer.component';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

@Component({
  selector: 'fc-requirements-workspace',
  standalone: true,
  imports: [DatePipe, FormsModule, RouterLink, DetailDrawerComponent, StatusBadgeComponent],
  template: `
    <div class="space-y-6">
      <!-- Header & Operator Controls -->
      <div class="flex flex-wrap items-start justify-between gap-4">
        <div>
          <h1 class="text-xl font-semibold">Requirements</h1>
          <p class="text-sm text-zinc-500">Contract V2 approved GitHub discovery, deterministic validation, and non-executable Jira provisioning.</p>
        </div>
        <div class="flex flex-wrap gap-2">
          <button type="button" (click)="runSync(true)" [disabled]="busy()"
                  class="px-3.5 py-2 text-xs font-medium rounded-md border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800 disabled:opacity-50">
            Dry Run (Validate Only)
          </button>
          <button type="button" (click)="runSync(false)" [disabled]="busy()"
                  class="px-3.5 py-2 text-xs font-medium rounded-md bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900 disabled:opacity-50">
            Sync Now
          </button>
          <button type="button" (click)="retry()" [disabled]="busy()"
                  class="px-3.5 py-2 text-xs font-medium rounded-md border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800 disabled:opacity-50">
            Retry Eligible
          </button>
          @if (overview()?.source?.isEnabled) {
            <button type="button" (click)="toggleSync(false)"
                    class="px-3.5 py-2 text-xs font-medium rounded-md border border-amber-300 text-amber-700 dark:text-amber-300">
              Pause Sync
            </button>
          } @else {
            <button type="button" (click)="toggleSync(true)"
                    class="px-3.5 py-2 text-xs font-medium rounded-md border border-emerald-300 text-emerald-700 dark:text-emerald-300">
              Resume Sync
            </button>
          }
        </div>
      </div>

      <!-- Sync Report / Visual Dry Run Preview -->
      @if (syncReport(); as r) {
        @if (!r.validateOnly) {
          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900 text-sm space-y-3">
            <div class="flex items-center justify-between">
              <span class="font-semibold">Sync Execution Result ({{ r.success ? 'Success' : 'Failed' }})</span>
              <button type="button" (click)="syncReport.set(null)" class="text-xs text-zinc-400 hover:text-zinc-700">✕</button>
            </div>
            <div class="grid grid-cols-2 sm:grid-cols-5 gap-2">
              <div class="p-2.5 rounded border border-zinc-200 dark:border-zinc-800 bg-zinc-50/70 dark:bg-zinc-950/40">
                <div class="text-[11px] uppercase text-zinc-500">Created</div>
                <div class="text-lg font-mono font-semibold text-emerald-600 dark:text-emerald-400">{{ r.createdCount ?? 0 }}</div>
              </div>
              <div class="p-2.5 rounded border border-zinc-200 dark:border-zinc-800 bg-zinc-50/70 dark:bg-zinc-950/40">
                <div class="text-[11px] uppercase text-zinc-500">Already Provisioned</div>
                <div class="text-lg font-mono font-semibold">{{ r.alreadyProvisionedCount ?? 0 }}</div>
              </div>
              <div class="p-2.5 rounded border border-zinc-200 dark:border-zinc-800 bg-zinc-50/70 dark:bg-zinc-950/40">
                <div class="text-[11px] uppercase text-zinc-500">Reconciled</div>
                <div class="text-lg font-mono font-semibold text-sky-600 dark:text-sky-400">{{ r.reconciledCount ?? 0 }}</div>
              </div>
              <div class="p-2.5 rounded border border-zinc-200 dark:border-zinc-800 bg-zinc-50/70 dark:bg-zinc-950/40">
                <div class="text-[11px] uppercase text-zinc-500">Skipped</div>
                <div class="text-lg font-mono font-semibold text-zinc-500">{{ r.skippedCount ?? 0 }}</div>
              </div>
              <div class="p-2.5 rounded border border-zinc-200 dark:border-zinc-800 bg-zinc-50/70 dark:bg-zinc-950/40">
                <div class="text-[11px] uppercase text-zinc-500">Failed</div>
                <div class="text-lg font-mono font-semibold text-rose-600 dark:text-rose-400">{{ r.failedCount ?? 0 }}</div>
              </div>
            </div>
            <div class="font-mono text-xs text-zinc-500">
              Files scanned: {{ r.filesScanned }} · Discovered: {{ r.discoveredCount }} · Validated: {{ r.validatedCount }} · Provisioned: {{ r.provisionedCount }} · Rejected/Blocked: {{ r.rejectedOrBlockedCount }}
            </div>
            @for (m of r.messages; track $index) {
              <div class="font-mono text-xs text-zinc-700 dark:text-zinc-300">• {{ m }}</div>
            }
          </div>
        } @else {
          <div class="rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/80 p-5 space-y-5">
            <!-- Dry Run Header -->
            <div class="flex flex-wrap items-center justify-between gap-3 border-b border-zinc-200 dark:border-zinc-800 pb-3">
              <div class="flex flex-wrap items-center gap-2.5">
                <h2 class="text-base font-semibold">Dry Run Preview</h2>
                <fc-status-badge status="Paused" label="Read-Only · No Jira Writes"></fc-status-badge>
                @if (!r.success) {
                  <fc-status-badge status="Failed" label="Scan Failed"></fc-status-badge>
                }
              </div>
              <button type="button" (click)="syncReport.set(null)" class="text-xs px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700 text-zinc-500 hover:text-zinc-800 dark:hover:text-zinc-200">Close Preview ✕</button>
            </div>

            <!-- Summary Counts -->
            <div class="grid grid-cols-2 sm:grid-cols-5 gap-3">
              <div class="p-3 rounded-md border border-zinc-200 dark:border-zinc-800 bg-zinc-50/70 dark:bg-zinc-950/40">
                <div class="text-[11px] uppercase text-zinc-500">Scanned</div>
                <div class="text-xl font-mono font-semibold mt-0.5">{{ r.filesScanned }}</div>
              </div>
              <div class="p-3 rounded-md border border-zinc-200 dark:border-zinc-800 bg-zinc-50/70 dark:bg-zinc-950/40">
                <div class="text-[11px] uppercase text-zinc-500">Validated</div>
                <div class="text-xl font-mono font-semibold mt-0.5 text-emerald-600 dark:text-emerald-400">{{ r.validatedCount }}</div>
              </div>
              <div class="p-3 rounded-md border border-zinc-200 dark:border-zinc-800 bg-zinc-50/70 dark:bg-zinc-950/40">
                <div class="text-[11px] uppercase text-zinc-500">Planned Jira Tickets</div>
                <div class="text-xl font-mono font-semibold mt-0.5 text-sky-600 dark:text-sky-400">{{ r.plannedJiraTicketsCount ?? 0 }}</div>
              </div>
              <div class="p-3 rounded-md border border-zinc-200 dark:border-zinc-800 bg-zinc-50/70 dark:bg-zinc-950/40">
                <div class="text-[11px] uppercase text-zinc-500">Rejected</div>
                <div class="text-xl font-mono font-semibold mt-0.5 text-rose-600 dark:text-rose-400">{{ r.rejectedCount ?? 0 }}</div>
              </div>
              <div class="p-3 rounded-md border border-zinc-200 dark:border-zinc-800 bg-zinc-50/70 dark:bg-zinc-950/40">
                <div class="text-[11px] uppercase text-zinc-500">Blocked</div>
                <div class="text-xl font-mono font-semibold mt-0.5 text-amber-600 dark:text-amber-400">{{ r.blockedCount ?? 0 }}</div>
              </div>
            </div>

            <!-- Requirement Previews -->
            @for (p of r.previews || []; track p.gitHubPath) {
              <div class="rounded-lg border border-zinc-200 dark:border-zinc-800 bg-zinc-50/40 dark:bg-zinc-950/30 p-4 space-y-4">
                <!-- Requirement Title, ID, Version & Links -->
                <div class="flex flex-wrap items-start justify-between gap-3">
                  <div class="space-y-1">
                    <div class="flex flex-wrap items-center gap-2">
                      <span class="text-sm font-semibold text-zinc-900 dark:text-zinc-100">{{ p.title || p.gitHubPath }}</span>
                      <fc-status-badge [status]="previewOverallBadge(p.overallState)" [label]="p.overallState"></fc-status-badge>
                      @if (p.projectId) {
                        <span class="px-2 py-0.5 rounded text-[11px] font-mono border border-zinc-200 dark:border-zinc-700 bg-white dark:bg-zinc-900">{{ p.projectId }}</span>
                      }
                    </div>
                    <div class="flex flex-wrap items-center gap-x-4 gap-y-1 text-xs font-mono text-zinc-500">
                      @if (p.requirementId) {
                        <span>{{ p.requirementId }} · v{{ p.version }}</span>
                      }
                      <span>Path: {{ p.gitHubPath }}</span>
                      @if (p.gitHubBlobUrl) {
                        <a [href]="p.gitHubBlobUrl" target="_blank" rel="noopener noreferrer" class="underline text-sky-600 dark:text-sky-400">GitHub Source ↗</a>
                      }
                      @if (p.sourceRepository) {
                        <span>Source: {{ p.sourceRepository }}@{{ (p.sourceCommit || '').slice(0, 8) }}</span>
                      }
                      @if (p.knowledgeRevision !== null && p.knowledgeRevision !== undefined) {
                        <span>Knowledge: rev {{ p.knowledgeRevision }} ({{ (p.knowledgeCommit || '').slice(0, 8) }})</span>
                      }
                    </div>
                    @if (p.objective) {
                      <p class="text-xs text-zinc-600 dark:text-zinc-400 pt-1">{{ p.objective }}</p>
                    }
                  </div>
                  @if (p.payloadHash) {
                    <div class="text-[11px] font-mono text-zinc-500 bg-white dark:bg-zinc-900 px-2.5 py-1 rounded border border-zinc-200 dark:border-zinc-800" [title]="p.payloadHash">
                      SHA-256: {{ p.payloadHash.slice(0, 16) }}…
                    </div>
                  }
                </div>

                <!-- Provenance & Jira Status Cards -->
                <div class="grid grid-cols-1 lg:grid-cols-2 gap-3">
                  <!-- GitHub PR Provenance Evidence -->
                  <div class="p-3.5 rounded-md border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/70 space-y-2">
                    <div class="flex items-center justify-between">
                      <span class="text-xs font-semibold uppercase tracking-wider text-zinc-500">GitHub PR Provenance</span>
                      <fc-status-badge [status]="p.provenance?.verified ? 'Ok' : 'Rejected'" [label]="p.provenance?.verified ? 'PASS' : 'FAIL'"></fc-status-badge>
                    </div>
                    <div class="grid grid-cols-2 gap-x-3 gap-y-1 text-xs font-mono">
                      <div>
                        <span class="text-zinc-500">PR:</span>
                        @if (p.provenance?.pullRequestUrl) {
                          <a [href]="p.provenance.pullRequestUrl" target="_blank" rel="noopener noreferrer" class="ml-1 underline text-sky-600 dark:text-sky-400">#{{ p.provenance.pullRequestNumber }} ↗</a>
                        } @else {
                          <span class="ml-1">None</span>
                        }
                      </div>
                      <div><span class="text-zinc-500">Branch:</span> {{ p.provenance?.branch || '—' }}</div>
                      <div><span class="text-zinc-500">Author:</span> {{ p.provenance?.actorLogin || '—' }} @if (p.provenance?.actorId) { <span>(id={{ p.provenance.actorId }})</span> }</div>
                      <div><span class="text-zinc-500">Merged By:</span> {{ p.provenance?.mergedByLogin || '—' }} @if (p.provenance?.mergedById) { <span>(id={{ p.provenance.mergedById }})</span> }</div>
                      <div class="col-span-2 truncate"><span class="text-zinc-500">Commit / Merge SHA:</span> {{ p.provenance?.mergeCommitSha || p.provenance?.commitSha || '—' }}</div>
                    </div>
                    <div class="text-xs text-zinc-600 dark:text-zinc-400">{{ p.provenance?.detail }}</div>
                  </div>

                  <!-- Jira Mapping & Connection Status -->
                  <div class="p-3.5 rounded-md border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/70 space-y-2">
                    <div class="flex items-center justify-between">
                      <span class="text-xs font-semibold uppercase tracking-wider text-zinc-500">Jira Mapping & Connection</span>
                      <fc-status-badge [status]="(p.jira?.jiraConnected && p.jira?.mappingFound) ? 'Connected' : (p.jira?.jiraConfigured ? 'Warning' : 'Rejected')"
                                       [label]="p.jira?.jiraConnected ? 'Connected' : (p.jira?.jiraConfigured ? 'Check Failed' : 'Unconfigured')"></fc-status-badge>
                    </div>
                    <div class="grid grid-cols-2 gap-x-3 gap-y-1 text-xs font-mono">
                      <div><span class="text-zinc-500">Mapping:</span> {{ p.jira?.mappingFound ? (p.jira.projectId + ' → ' + p.jira.jiraProjectKey) : 'Missing' }}</div>
                      <div><span class="text-zinc-500">Issue Type:</span> {{ p.jira?.taskIssueType || '—' }}</div>
                      <div><span class="text-zinc-500">Initial Status:</span> {{ p.jira?.initialStatus || '—' }} (Manual Gate)</div>
                      <div><span class="text-zinc-500">Link Type:</span> {{ p.jira?.dependencyLinkType || '—' }}</div>
                      <div class="col-span-2"><span class="text-zinc-500">Parent Epic:</span> {{ p.jira?.createParentEpic ? 'Yes' : 'No (1 feature = 1 ticket)' }}</div>
                    </div>
                    <div class="text-xs text-zinc-600 dark:text-zinc-400">
                      {{ p.jira?.jiraConnectionDetail }}
                      @if (p.jira?.lastVerifiedAtUtc) {
                        <span class="text-zinc-500"> · Last verified: {{ p.jira.lastVerifiedAtUtc | date:'mediumTime' }}</span>
                      }
                    </div>
                  </div>
                </div>

                <!-- Individual Validation Checks -->
                <div class="space-y-2">
                  <div class="text-xs font-semibold uppercase tracking-wider text-zinc-500">Validation Checks</div>
                  <div class="grid grid-cols-1 md:grid-cols-2 gap-2">
                    @for (chk of p.checks || []; track chk.name) {
                      <div class="px-3 py-2 rounded-md border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/70 flex items-start justify-between gap-3">
                        <div class="min-w-0">
                          <div class="text-xs font-medium text-zinc-900 dark:text-zinc-100">{{ chk.name }}</div>
                          <div class="text-[11px] text-zinc-500 break-words">{{ chk.detail }}</div>
                        </div>
                        <div class="shrink-0">
                          <fc-status-badge [status]="checkBadgeStatus(chk.state)" [label]="chk.state"></fc-status-badge>
                        </div>
                      </div>
                    }
                  </div>
                </div>

                <!-- Simple Task Dependency Graph -->
                @if (p.dependencyGraph?.length > 0) {
                  <div class="space-y-2">
                    <div class="text-xs font-semibold uppercase tracking-wider text-zinc-500">Task Dependency Graph</div>
                    <div class="grid grid-cols-1 md:grid-cols-3 gap-2">
                      @for (node of p.dependencyGraph; track node.taskId) {
                        <div class="p-3 rounded-md border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/70 space-y-1.5">
                          <div class="flex items-center justify-between gap-2">
                            <span class="font-mono text-xs font-semibold text-zinc-900 dark:text-zinc-100">{{ node.taskId }}</span>
                            @if (node.dependsOn?.length > 0) {
                              <span class="text-[11px] font-mono px-1.5 py-0.5 rounded bg-sky-50 dark:bg-sky-950/50 text-sky-700 dark:text-sky-300 border border-sky-200 dark:border-sky-900">
                                Blocked by: {{ node.dependsOn.join(', ') }}
                              </span>
                            } @else {
                              <span class="text-[11px] font-mono px-1.5 py-0.5 rounded bg-zinc-100 dark:bg-zinc-800 text-zinc-600 dark:text-zinc-400">
                                Root
                              </span>
                            }
                          </div>
                          <div class="text-xs text-zinc-700 dark:text-zinc-300">{{ node.title }}</div>
                        </div>
                      }
                    </div>
                  </div>
                }

                <!-- Expandable Planned Jira Tickets Preview -->
                @if (p.plannedTickets?.length > 0) {
                  <div class="space-y-2">
                    <div class="flex items-center justify-between">
                      <div class="text-xs font-semibold uppercase tracking-wider text-zinc-500">
                        Planned Jira Tickets ({{ p.plannedTickets.length }}) — Generated via JiraProvisionerService
                      </div>
                      <div class="flex items-center gap-2 text-xs">
                        <button type="button" (click)="setAllTickets(p, true)" class="underline text-zinc-500 hover:text-zinc-800 dark:hover:text-zinc-200">Expand All</button>
                        <button type="button" (click)="setAllTickets(p, false)" class="underline text-zinc-500 hover:text-zinc-800 dark:hover:text-zinc-200">Collapse All</button>
                      </div>
                    </div>
                    <div class="space-y-2">
                      @for (t of p.plannedTickets; track t.taskId) {
                        <div class="rounded-md border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/80 overflow-hidden">
                          <button type="button" (click)="toggleTicket(p.gitHubPath, t.taskId)"
                                  class="w-full px-3.5 py-2.5 flex flex-wrap items-center justify-between gap-2 text-left hover:bg-zinc-50 dark:hover:bg-zinc-900">
                            <div class="flex flex-wrap items-center gap-2 min-w-0">
                              <span class="px-2 py-0.5 rounded text-[11px] font-mono border border-zinc-200 dark:border-zinc-700 bg-zinc-50 dark:bg-zinc-950">{{ t.issueType }}</span>
                              <span class="text-xs font-medium text-zinc-900 dark:text-zinc-100 truncate">{{ t.summary }}</span>
                            </div>
                            <div class="flex items-center gap-2 shrink-0 text-[11px] font-mono text-zinc-500">
                              <fc-status-badge status="Paused" [label]="'Initial: ' + t.initialStatus"></fc-status-badge>
                              @if (t.dependencies?.length > 0) {
                                <span>Blocked by: {{ t.dependencies.join(', ') }}</span>
                              }
                              @if (t.blocksTasks?.length > 0) {
                                <span>Blocks: {{ t.blocksTasks.join(', ') }}</span>
                              }
                              <span>{{ isTicketExpanded(p.gitHubPath, t.taskId) ? '▾ Hide' : '▸ Preview' }}</span>
                            </div>
                          </button>

                          @if (isTicketExpanded(p.gitHubPath, t.taskId)) {
                            <div class="border-t border-zinc-200 dark:border-zinc-800 p-3.5 space-y-3 text-xs bg-zinc-50/50 dark:bg-zinc-950/40">
                              <div class="flex flex-wrap gap-x-4 gap-y-1 font-mono text-[11px] text-zinc-500">
                                <span>Task ID: {{ t.taskId }}</span>
                                <span>Kind: {{ t.kind }}</span>
                                <span>Correlation: {{ t.correlationToken }}</span>
                                <span>Blocked by: {{ t.dependencies?.length ? t.dependencies.join(', ') : 'None' }}</span>
                                @if (t.blocksTasks?.length > 0) {
                                  <span>Blocks: {{ t.blocksTasks.join(', ') }}</span>
                                }
                              </div>

                              <div>
                                <div class="font-semibold text-[11px] uppercase tracking-wider text-zinc-500 mb-1">Exact Jira Description Payload</div>
                                <pre class="p-3 rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-950 text-zinc-800 dark:text-zinc-200 font-mono text-[11px] whitespace-pre-wrap max-h-64 overflow-auto">{{ t.description }}</pre>
                              </div>

                              <div class="grid grid-cols-1 md:grid-cols-3 gap-3">
                                <div class="p-2.5 rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
                                  <div class="font-semibold text-[11px] uppercase text-zinc-500 mb-1">Technical Requirements ({{ t.technicalRequirements?.length || 0 }})</div>
                                  <ul class="list-disc pl-4 space-y-0.5 text-[11px] text-zinc-700 dark:text-zinc-300">
                                    @for (tr of t.technicalRequirements || []; track $index) {
                                      <li>{{ tr }}</li>
                                    }
                                  </ul>
                                </div>
                                <div class="p-2.5 rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
                                  <div class="font-semibold text-[11px] uppercase text-zinc-500 mb-1">Acceptance Criteria ({{ t.acceptanceCriteria?.length || 0 }})</div>
                                  <ul class="list-disc pl-4 space-y-0.5 text-[11px] text-zinc-700 dark:text-zinc-300">
                                    @for (ac of t.acceptanceCriteria || []; track $index) {
                                      <li>{{ ac }}</li>
                                    }
                                  </ul>
                                </div>
                                <div class="p-2.5 rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
                                  <div class="font-semibold text-[11px] uppercase text-zinc-500 mb-1">Tests ({{ t.tests?.length || 0 }})</div>
                                  <ul class="list-disc pl-4 space-y-0.5 text-[11px] text-zinc-700 dark:text-zinc-300">
                                    @for (ts of t.tests || []; track $index) {
                                      <li>{{ ts }}</li>
                                    }
                                  </ul>
                                </div>
                              </div>
                            </div>
                          }
                        </div>
                      }
                    </div>
                  </div>
                }

                <!-- Collapsed Advanced Details (Raw Validation Logs) -->
                <details class="rounded-md border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
                  <summary class="px-3.5 py-2 text-xs font-medium text-zinc-600 dark:text-zinc-400 cursor-pointer select-none">
                    Advanced Details — Raw Validation Logs ({{ p.rawLogs?.length || 0 }})
                  </summary>
                  <div class="border-t border-zinc-200 dark:border-zinc-800 p-3 font-mono text-[11px] text-zinc-700 dark:text-zinc-300 space-y-1 bg-zinc-950/90 text-zinc-200">
                    @for (l of p.rawLogs || []; track $index) {
                      <div>{{ l }}</div>
                    }
                  </div>
                </details>
              </div>
            } @empty {
              <div class="p-4 rounded border border-zinc-200 dark:border-zinc-800 text-xs text-zinc-500">
                @for (m of r.messages || []; track $index) {
                  <div class="font-mono">• {{ m }}</div>
                } @empty {
                  <div>No approved requirement files found matching the configured repository/prefix.</div>
                }
              </div>
            }
          </div>
        }
      }

      <!-- Combined Telemetry & Summary Strip -->
      @if (overview(); as o) {
        <div class="grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-5 gap-3">
          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
            <div class="text-xs uppercase text-zinc-500">Sync Mode</div>
            <div class="mt-2">
              <fc-status-badge [status]="o.source.isEnabled ? 'Running' : 'Paused'" [label]="o.source.isEnabled ? 'Polling Enabled' : 'Paused (Safe)'"></fc-status-badge>
            </div>
            <div class="mt-2 text-xs font-mono text-zinc-500 truncate">{{ o.source.repoOwner }}/{{ o.source.repoName }}@{{ o.source.branch }}</div>
          </div>

          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
            <div class="text-xs uppercase text-zinc-500">Pending</div>
            <div class="text-2xl font-mono font-semibold mt-1">{{ o.pendingCount }}</div>
            <div class="text-xs text-zinc-500 mt-1">Last sync: {{ o.source.lastSuccessfulSyncAtUtc ? (o.source.lastSuccessfulSyncAtUtc | date:'shortTime') : 'Never' }}</div>
          </div>

          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
            <div class="text-xs uppercase text-zinc-500">Completed</div>
            <div class="text-2xl font-mono font-semibold mt-1 text-emerald-600">{{ o.completedCount }}</div>
            <div class="text-xs text-zinc-500 mt-1">Provisioned cleanly</div>
          </div>

          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
            <div class="text-xs uppercase text-zinc-500">Blocked / Rejected</div>
            <div class="text-2xl font-mono font-semibold mt-1 text-rose-600">{{ o.failedOrBlockedCount }}</div>
            <div class="text-xs text-zinc-500 mt-1">Fail-closed or manual gate</div>
          </div>

          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
            <div class="flex items-center justify-between">
              <span class="text-xs uppercase text-zinc-500">Jira Tickets</span>
              <button type="button" (click)="load(true)" class="text-xs underline text-zinc-500">Test Jira</button>
            </div>
            <div class="text-2xl font-mono font-semibold mt-1">{{ o.createdJiraTicketsCount }}</div>
            <div class="text-xs mt-1 truncate">
              <fc-status-badge [status]="o.jiraConnected ? 'Connected' : (o.jiraConfigured && o.jiraLastVerifiedAtUtc ? 'Failed' : 'Warning')" [label]="o.jiraConnectionDetail"></fc-status-badge>
            </div>
            <div class="text-[11px] text-zinc-500 mt-1">
              Last verified: {{ o.jiraLastVerifiedAtUtc ? (o.jiraLastVerifiedAtUtc | date:'mediumTime') : 'Never' }}
            </div>
          </div>
        </div>

        <div class="flex flex-wrap items-center justify-between gap-3 text-xs text-zinc-500">
          <div class="flex flex-wrap items-center gap-4">
            <span>GitHub Policy & Jira Credentials: <a routerLink="/settings/integrations" class="underline text-zinc-800 dark:text-zinc-200">Settings → Integrations & Credentials</a></span>
            <span>Project-to-Jira Mappings: <a routerLink="/control-center/projects" class="underline text-zinc-800 dark:text-zinc-200">Control Center → Projects</a></span>
          </div>
          <input [ngModel]="search()" (ngModelChange)="search.set($event)" placeholder="Filter by requirement ID, project, or title..."
                 class="w-72 px-3 py-2 text-sm rounded-md border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900 text-zinc-900 dark:text-zinc-100" />
        </div>
      }

      <!-- Incoming Requirements Table -->
      <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
        <table class="w-full text-left border-collapse text-sm">
          <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-xs">
            <tr>
              <th class="px-4 py-3 font-medium">Requirement ID / Title</th>
              <th class="px-4 py-3 font-medium">Project / Pin</th>
              <th class="px-4 py-3 font-medium">PR Provenance</th>
              <th class="px-4 py-3 font-medium">Validation</th>
              <th class="px-4 py-3 font-medium">Processing</th>
              <th class="px-4 py-3 font-medium">Tasks</th>
            </tr>
          </thead>
          <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
            @for (r of filtered(); track r.id) {
              <tr class="hover:bg-zinc-50 dark:hover:bg-zinc-900/80 cursor-pointer" (click)="openDetail(r)">
                <td class="px-4 py-3">
                  <div class="font-medium text-zinc-900 dark:text-zinc-100">{{ r.title }}</div>
                  <div class="text-xs font-mono text-zinc-500 mt-0.5">{{ r.requirementId }} · v{{ r.version }}</div>
                </td>
                <td class="px-4 py-3 font-mono text-xs">
                  <div>{{ r.projectId }} · k-rev {{ r.knowledgeRevision }}</div>
                  <div class="text-zinc-400">src {{ r.sourceCommit.slice(0, 8) }}</div>
                </td>
                <td class="px-4 py-3">
                  <fc-status-badge [status]="r.provenanceVerified ? 'Ok' : 'Rejected'"
                                   [label]="r.publicationPrNumber ? ('PR #' + r.publicationPrNumber + ' · ' + (r.publisherIdentity || 'verified')) : (r.publisherIdentity || 'Unverified')">
                  </fc-status-badge>
                </td>
                <td class="px-4 py-3"><fc-status-badge [status]="r.validationStatus"></fc-status-badge></td>
                <td class="px-4 py-3"><fc-status-badge [status]="r.processingState"></fc-status-badge></td>
                <td class="px-4 py-3 font-mono">{{ r.taskCount }}</td>
              </tr>
            } @empty {
              <tr><td colspan="6" class="px-4 py-8 text-center text-zinc-500">No incoming requirements recorded yet. Click "Dry Run (Validate Only)" or "Sync Now" to discover approved files.</td></tr>
            }
          </tbody>
        </table>
      </div>

      <!-- Detail Inspection Drawer -->
      <fc-detail-drawer [open]="!!detail()" [title]="detail()?.requirement?.requirementId || ''" subtitle="Approved Requirement Inspection" (close)="detail.set(null)">
        @if (detail(); as d) {
          <div class="space-y-4 text-sm">
            <div class="p-3.5 rounded-lg border border-zinc-200 dark:border-zinc-800 space-y-1.5 font-mono text-xs">
              <div><span class="text-zinc-500">Payload SHA-256:</span> {{ d.requirement.payloadHash }}</div>
              <div><span class="text-zinc-500">Provenance:</span> {{ d.requirement.provenanceDetail }}</div>
              @if (d.requirement.publicationPrNumber) {
                <div><span class="text-zinc-500">Publication PR:</span> #{{ d.requirement.publicationPrNumber }} ({{ d.requirement.mergeCommitSha }})</div>
              }
              <div><a [href]="d.requirement.gitHubBlobUrl" target="_blank" rel="noopener noreferrer" class="underline text-sky-600 dark:text-sky-400">Open Immutable Source on GitHub ↗</a></div>
            </div>
            @if (d.requirement.lastError) {
              <div class="p-3.5 rounded-lg border border-rose-200 dark:border-rose-900 bg-rose-50 dark:bg-rose-950/40 text-xs text-rose-700 dark:text-rose-300">
                {{ d.requirement.lastError }}
              </div>
            }
            @if (d.jiraTickets?.length > 0) {
              <div class="space-y-2">
                <div class="font-semibold text-xs uppercase tracking-wider text-zinc-500">Created Jira Feature Tickets (Manual Review Gate Active)</div>
                @for (t of d.jiraTickets; track t.id) {
                  <div class="px-3.5 py-2 rounded border border-zinc-200 dark:border-zinc-800 flex justify-between font-mono text-xs">
                    <span>{{ t.taskId }} → <a [href]="t.jiraBrowseUrl" target="_blank" rel="noopener noreferrer" class="underline text-sky-600 dark:text-sky-400">{{ t.jiraIssueKey }} ↗</a></span>
                    <span class="text-zinc-500">{{ t.issueType }} · {{ t.initialStatus }}</span>
                  </div>
                }
              </div>
            }
            <div>
              <div class="font-semibold text-xs uppercase tracking-wider text-zinc-500 mb-1.5">Approved Payload JSON</div>
              <pre class="p-3 rounded-lg bg-zinc-950 text-zinc-200 font-mono text-xs max-h-80 overflow-auto">{{ d.requirement.payloadJson }}</pre>
            </div>
          </div>
        }
      </fc-detail-drawer>
    </div>
  `
})
export class RequirementsWorkspaceComponent implements OnInit, OnDestroy {
  private readonly api = inject(ApiService);
  private readonly realtime = inject(RealtimeService);
  private sub?: Subscription;

  readonly overview = signal<any>(null);
  readonly items = signal<IncomingRequirementDto[]>([]);
  readonly detail = signal<any>(null);
  readonly syncReport = signal<any>(null);
  readonly expandedTickets = signal<Record<string, boolean>>({});
  readonly busy = signal(false);
  readonly search = signal('');

  readonly filtered = computed(() => {
    const q = this.search().toLowerCase();
    return this.items().filter(i => !q ||
      i.requirementId.toLowerCase().includes(q) ||
      i.projectId.toLowerCase().includes(q) ||
      i.title.toLowerCase().includes(q));
  });

  ngOnInit() {
    this.load(false);
    this.sub = this.realtime.events$.subscribe(e => {
      if (e.name.startsWith('requirements')) this.load(false);
    });
  }

  ngOnDestroy() { this.sub?.unsubscribe(); }

  async load(testConnections = false) {
    const [o, list] = await Promise.all([
      this.api.getRequirementOverview(testConnections),
      this.api.listIncomingRequirements()
    ]);
    this.overview.set(o);
    this.items.set(list);
  }

  async openDetail(r: IncomingRequirementDto) {
    this.detail.set(await this.api.getIncomingRequirementDetail(r.id));
  }

  async runSync(validateOnly: boolean) {
    this.busy.set(true);
    try {
      this.syncReport.set(await this.api.triggerRequirementSync(validateOnly));
      await this.load(false);
    } finally { this.busy.set(false); }
  }

  async retry() {
    this.busy.set(true);
    try {
      this.syncReport.set(await this.api.retryEligibleRequirements());
      await this.load(false);
    } finally { this.busy.set(false); }
  }

  async toggleSync(enabled: boolean) {
    if (enabled) await this.api.resumeRequirementSync();
    else await this.api.pauseRequirementSync();
    await this.load(false);
  }

  previewOverallBadge(state: string): string {
    if (state === 'VALIDATED' || state === 'ALREADY_SYNCED') return 'Valid';
    if (state === 'BLOCKED') return 'Warning';
    return 'Rejected';
  }

  checkBadgeStatus(state: string): string {
    if (state === 'PASS') return 'Valid';
    if (state === 'FAIL') return 'Rejected';
    return 'Unknown';
  }

  isTicketExpanded(reqKey: string, taskId: string): boolean {
    return !!this.expandedTickets()[`${reqKey}::${taskId}`];
  }

  toggleTicket(reqKey: string, taskId: string) {
    const key = `${reqKey}::${taskId}`;
    this.expandedTickets.update(curr => ({ ...curr, [key]: !curr[key] }));
  }

  setAllTickets(p: any, expanded: boolean) {
    this.expandedTickets.update(curr => {
      const next = { ...curr };
      for (const t of p.plannedTickets || []) {
        next[`${p.gitHubPath}::${t.taskId}`] = expanded;
      }
      return next;
    });
  }
}
