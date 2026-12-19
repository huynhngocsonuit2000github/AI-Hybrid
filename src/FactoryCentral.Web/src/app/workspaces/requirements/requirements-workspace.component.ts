import { Component, OnDestroy, OnInit, computed, inject, signal } from '@angular/core';
import { DatePipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { Subscription } from 'rxjs';
import { ApiService } from '../../core/api.service';
import { RealtimeService } from '../../core/realtime.service';
import { IncomingRequirementDto, JiraMappingDto, ProjectConfigView } from '../../core/models';
import { DetailDrawerComponent } from '../../shared/detail-drawer.component';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

@Component({
  selector: 'fc-requirements-workspace',
  standalone: true,
  imports: [DatePipe, FormsModule, RouterLink, DetailDrawerComponent, StatusBadgeComponent],
  template: `
    <div class="space-y-4">
      <!-- Header & Operator Controls -->
      <div class="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 class="text-xl font-semibold">Requirements</h1>
          <p class="text-xs text-zinc-500">GitHub discovery, deterministic validation, and non-executable Jira provisioning scoped by project.</p>
        </div>
        <div class="flex flex-wrap items-center gap-2">
          <button type="button" (click)="refreshGitHub()" [disabled]="busy()"
                  class="px-3 py-1.5 text-xs font-medium rounded-md border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800 disabled:opacity-50">
            {{ busyAction() === 'refresh' ? 'Refreshing...' : 'Refresh GitHub' }}
          </button>
          <button type="button" (click)="runSync(true)" [disabled]="busy()"
                  class="px-3 py-1.5 text-xs font-medium rounded-md border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800 disabled:opacity-50">
            {{ busyAction() === 'dry-run' ? 'Running Dry Run...' : (selectedProjectId() ? ('Dry Run (' + selectedProjectId() + ')') : 'Dry Run') }}
          </button>
          <button type="button" (click)="runSync(false)" [disabled]="busy()"
                  class="px-3 py-1.5 text-xs font-medium rounded-md bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900 disabled:opacity-50">
            {{ busyAction() === 'sync' ? 'Syncing...' : (selectedProjectId() ? ('Sync ' + selectedProjectId()) : 'Sync Now') }}
          </button>
          <button type="button" (click)="retry()" [disabled]="busy()"
                  class="px-3 py-1.5 text-xs font-medium rounded-md border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800 disabled:opacity-50">
            {{ busyAction() === 'retry' ? 'Retrying...' : 'Retry' }}
          </button>
          @if (overview()?.source?.isEnabled) {
            <button type="button" (click)="toggleSync(false)" [disabled]="busy()"
                    class="px-3 py-1.5 text-xs font-medium rounded-md border border-amber-300 text-amber-700 dark:text-amber-300 disabled:opacity-50">
              {{ busyAction() === 'toggle' ? 'Pausing...' : 'Pause Sync' }}
            </button>
          } @else {
            <button type="button" (click)="toggleSync(true)" [disabled]="busy()"
                    class="px-3 py-1.5 text-xs font-medium rounded-md border border-emerald-300 text-emerald-700 dark:text-emerald-300 disabled:opacity-50">
              {{ busyAction() === 'toggle' ? 'Resuming...' : 'Resume Sync' }}
            </button>
          }
        </div>
      </div>

      @if (feedback(); as fb) {
        <div class="px-3.5 py-2 rounded-lg border text-xs flex items-center justify-between gap-2"
             [class]="fb.ok
               ? 'border-emerald-300 dark:border-emerald-900 bg-emerald-50 dark:bg-emerald-950/30 text-emerald-800 dark:text-emerald-300'
               : 'border-rose-300 dark:border-rose-900 bg-rose-50 dark:bg-rose-950/30 text-rose-800 dark:text-rose-300'">
          <span>{{ fb.text }}</span>
          <button type="button" (click)="feedback.set(null)" class="opacity-60 hover:opacity-100">✕</button>
        </div>
      }

      <!-- Compact Project Scope Selector -->
      <div class="px-3.5 py-2.5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-2">
        <div class="flex flex-wrap items-center gap-1.5">
          <span class="text-[11px] font-semibold uppercase tracking-wider text-zinc-500 mr-1">Project:</span>
          <button type="button" (click)="selectProject('')"
                  class="px-2.5 py-1 text-xs rounded border transition font-medium"
                  [class]="selectedProjectId() === ''
                    ? 'bg-zinc-900 text-white border-zinc-900 dark:bg-zinc-100 dark:text-zinc-900 dark:border-zinc-100'
                    : 'border-zinc-200 dark:border-zinc-700 text-zinc-700 dark:text-zinc-300 hover:bg-zinc-100 dark:hover:bg-zinc-800'">
            All ({{ items().length }})
          </button>
          @for (pt of projectTabs(); track pt.projectId) {
            <button type="button" (click)="selectProject(pt.projectId)"
                    class="px-2.5 py-1 text-xs rounded border transition flex items-center gap-1.5 font-mono"
                    [class]="selectedProjectId() === pt.projectId
                      ? 'bg-zinc-900 text-white border-zinc-900 dark:bg-zinc-100 dark:text-zinc-900 dark:border-zinc-100'
                      : 'border-zinc-200 dark:border-zinc-700 text-zinc-700 dark:text-zinc-300 hover:bg-zinc-100 dark:hover:bg-zinc-800'">
              <span>{{ pt.projectId }}</span>
              @if (pt.jiraKey) {
                <span class="px-1 py-0.5 text-[10px] rounded bg-zinc-200/80 dark:bg-zinc-800 text-zinc-800 dark:text-zinc-200">{{ pt.jiraKey }}</span>
              }
              @if (pt.reqCount > 0) {
                <span class="text-[10px] opacity-70">{{ pt.reqCount }}</span>
              }
              @if (pt.waitingGhCount > 0) {
                <span class="px-1 py-0.5 text-[10px] rounded bg-amber-200 dark:bg-amber-900/70 text-amber-900 dark:text-amber-200">{{ pt.waitingGhCount }} new</span>
              }
            </button>
          }
        </div>
        @if (selectedProjectContext(); as ctx) {
          <div class="pt-1.5 border-t border-zinc-200 dark:border-zinc-800 flex flex-wrap items-center justify-between gap-2 text-xs">
            <div class="flex flex-wrap items-center gap-2 font-mono">
              <fc-status-badge [status]="ctx.localProject ? (ctx.localProject.project.isExecutionEnabled ? 'Ready' : 'Paused') : 'Pending'"
                               [label]="ctx.localProject ? ('Onboarded · Execution ' + (ctx.localProject.project.isExecutionEnabled ? 'Enabled' : 'Disabled')) : 'Awaiting Onboarding'"></fc-status-badge>
              <span class="text-zinc-500">Jira: <strong class="text-zinc-900 dark:text-zinc-100">{{ ctx.mapping?.jiraProjectKey || ctx.localProject?.project?.projectKey || 'Unmapped' }}</strong></span>
              @if (ctx.outbox) {
                <span class="text-zinc-500">Metadata: <strong class="text-zinc-900 dark:text-zinc-100">{{ ctx.outbox.state }} (rev {{ ctx.outbox.revision }})</strong></span>
              }
            </div>
            <div class="flex items-center gap-3">
              @if (ctx.localProject; as lp) {
                <a [routerLink]="['/control-center/projects', lp.project.id]" [queryParams]="{ tab: 'requirements' }"
                   class="underline text-zinc-800 dark:text-zinc-200">Project Detail →</a>
              } @else {
                <a routerLink="/control-center/projects" class="underline text-sky-600 dark:text-sky-400">Onboard Project →</a>
              }
            </div>
          </div>
        }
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
                      @if (p.unifiedStatus) {
                        <fc-status-badge [status]="p.unifiedStatus" [label]="p.unifiedStatus"></fc-status-badge>
                      }
                      <fc-status-badge [status]="previewOverallBadge(p.overallState)" [label]="p.overallState"></fc-status-badge>
                      @if (p.projectId) {
                        <span class="px-2 py-0.5 rounded text-[11px] font-mono border border-zinc-200 dark:border-zinc-700 bg-white dark:bg-zinc-900">{{ p.projectId }}</span>
                      }
                    </div>
                    <div class="flex flex-wrap items-center gap-x-4 gap-y-1 text-xs font-mono text-zinc-500">
                      @if (p.requirementId) {
                        <span>{{ p.requirementId }} · v{{ p.version }}</span>
                      }
                      @if (p.baselineClassification) {
                        <span class="px-1.5 py-0.5 rounded bg-zinc-100 dark:bg-zinc-800 text-zinc-700 dark:text-zinc-300">Baseline: {{ p.baselineClassification }}</span>
                      }
                      <span>Path: {{ p.gitHubPath }}</span>
                      @if (p.gitHubBlobUrl) {
                        <a [href]="p.gitHubBlobUrl" target="_blank" rel="noopener noreferrer" class="underline text-sky-600 dark:text-sky-400">GitHub Source ↗</a>
                      }
                      @if (p.sourceRepository) {
                        <span>Target Repo: {{ p.sourceRepository }}&#64;{{ p.sourceBranch || 'main' }} ({{ (p.sourceCommit || 'pending').slice(0, 8) }})</span>
                      }
                      @if (p.knowledgeRevision !== null && p.knowledgeRevision !== undefined) {
                        <span>Knowledge: rev {{ p.knowledgeRevision }} ({{ (p.knowledgeCommit || '').slice(0, 8) }})</span>
                      }
                    </div>
                    @if (p.objective) {
                      <p class="text-xs text-zinc-600 dark:text-zinc-400 pt-1">{{ p.objective }}</p>
                    }
                  </div>
                  <div class="flex flex-col items-end gap-1.5">
                    @if (p.payloadHash) {
                      <div class="text-[11px] font-mono text-zinc-500 bg-white dark:bg-zinc-900 px-2.5 py-1 rounded border border-zinc-200 dark:border-zinc-800" [title]="p.payloadHash">
                        SHA-256: {{ p.payloadHash.slice(0, 16) }}…
                      </div>
                    }
                    @if (p.reviewedFingerprint) {
                      <div class="flex items-center gap-2">
                        <span class="text-[11px] font-mono px-2 py-0.5 rounded bg-emerald-50 dark:bg-emerald-950/40 text-emerald-700 dark:text-emerald-300 border border-emerald-200 dark:border-emerald-900" [title]="p.reviewedFingerprint">
                          Reviewed Fingerprint: {{ p.reviewedFingerprint.slice(0, 12) }}…
                        </span>
                        @if (p.willProvision && p.unifiedStatus !== 'Synced') {
                          <button type="button" (click)="syncFromPreview(p)" [disabled]="busy()"
                                  class="px-2.5 py-1 text-xs font-medium rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900 disabled:opacity-50">
                            Sync This Plan
                          </button>
                        }
                      </div>
                    }
                    @if (p.reviewInvalidationReason) {
                      <div class="text-[11px] font-mono text-amber-700 dark:text-amber-300">
                        {{ p.reviewInvalidationReason }}
                      </div>
                    }
                  </div>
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

                <!-- Existing Jira Issues (Duplicate Prevention / Idempotency) -->
                @if (p.existingIssues?.length > 0) {
                  <div class="space-y-1.5">
                    <div class="text-xs font-semibold uppercase tracking-wider text-zinc-500">Existing Jira Issues ({{ p.existingIssues.length }})</div>
                    <div class="grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-3 gap-2">
                      @for (ex of p.existingIssues; track ex.taskId) {
                        <div class="px-3 py-2 rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/70 flex items-center justify-between gap-2 font-mono text-xs">
                          <span>{{ ex.taskId }} → <a [href]="ex.jiraBrowseUrl" target="_blank" rel="noopener noreferrer" class="underline text-sky-600 dark:text-sky-400">{{ ex.jiraIssueKey }} ↗</a></span>
                          <span class="text-[11px] text-zinc-500">{{ ex.issueType }} · {{ ex.initialStatus }}</span>
                        </div>
                      }
                    </div>
                  </div>
                }

                <!-- Simple Task Dependency Graph -->
                @if (p.dependencyGraph?.length > 0) {
                  <div class="space-y-2">
                    <div class="flex flex-wrap items-center justify-between gap-2">
                      <div class="text-xs font-semibold uppercase tracking-wider text-zinc-500">
                        Task Dependency Graph ({{ p.dependencyGraph.length }} issues · {{ p.dependencyLinkCount ?? 0 }} links · {{ p.waveCount ?? 1 }} waves)
                      </div>
                    </div>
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

      <!-- Compact Telemetry Bar + Search -->
      @if (overview(); as o) {
        <div class="rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 grid grid-cols-2 lg:grid-cols-5 divide-y lg:divide-y-0 lg:divide-x divide-zinc-200 dark:divide-zinc-800 text-xs">
          <div class="px-3.5 py-2.5 flex items-center justify-between gap-2">
            <span class="text-zinc-500 uppercase text-[11px]">Polling</span>
            <fc-status-badge [status]="o.source.isEnabled ? 'Running' : 'Paused'" [label]="o.source.isEnabled ? 'Active' : 'Paused'"></fc-status-badge>
          </div>
          <div class="px-3.5 py-2.5 flex items-center justify-between gap-2">
            <div>
              <div class="text-zinc-500 uppercase text-[11px]">Waiting</div>
              <div class="text-[11px] text-zinc-400">{{ scopedPendingOnGitHub().length }} GitHub · {{ scopedCounts().pending }} queue</div>
            </div>
            <span class="text-lg font-mono font-semibold" [class.text-amber-600]="scopedPendingOnGitHub().length > 0">{{ scopedCounts().pending + scopedPendingOnGitHub().length }}</span>
          </div>
          <div class="px-3.5 py-2.5 flex items-center justify-between gap-2">
            <span class="text-zinc-500 uppercase text-[11px]">Synced</span>
            <span class="text-lg font-mono font-semibold text-emerald-600">{{ scopedCounts().completed }}</span>
          </div>
          <div class="px-3.5 py-2.5 flex items-center justify-between gap-2">
            <span class="text-zinc-500 uppercase text-[11px]">Blocked</span>
            <span class="text-lg font-mono font-semibold text-rose-600">{{ scopedCounts().blocked }}</span>
          </div>
          <div class="px-3.5 py-2.5 flex items-center justify-between gap-2">
            <div>
              <div class="text-zinc-500 uppercase text-[11px]">Jira ({{ o.createdJiraTicketsCount }})</div>
              <div class="text-[11px] text-zinc-500">{{ o.jiraConnected ? 'Connected' : (o.jiraConfigured ? 'Configured' : 'Unset') }}</div>
            </div>
            <button type="button" (click)="testJira()" [disabled]="busy()" class="px-2 py-1 text-[11px] rounded border border-zinc-200 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800 disabled:opacity-50">
              {{ busyAction() === 'test-jira' ? 'Testing...' : 'Test' }}
            </button>
          </div>
        </div>

        @if (selectedVersionSummary(); as vs) {
          <div class="rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 grid grid-cols-2 lg:grid-cols-5 divide-y lg:divide-y-0 lg:divide-x divide-zinc-200 dark:divide-zinc-800 text-xs">
            <div class="px-3.5 py-2">
              <div class="text-[11px] uppercase text-zinc-500">Discovered Version</div>
              <div class="text-base font-mono font-semibold">v{{ vs.latestDiscoveredVersion }}</div>
            </div>
            <div class="px-3.5 py-2">
              <div class="text-[11px] uppercase text-zinc-500">Approved Version</div>
              <div class="text-base font-mono font-semibold">{{ vs.latestApprovedVersion ? ('v' + vs.latestApprovedVersion) : '—' }}</div>
            </div>
            <div class="px-3.5 py-2">
              <div class="text-[11px] uppercase text-zinc-500">Applied Version</div>
              <div class="text-base font-mono font-semibold text-emerald-600">{{ vs.appliedVersion ? ('v' + vs.appliedVersion) : '—' }}</div>
            </div>
            <div class="px-3.5 py-2 flex items-center justify-between gap-2">
              <span class="text-[11px] uppercase text-zinc-500">Reconciliation</span>
              <fc-status-badge [status]="vs.reconciliationStatus"></fc-status-badge>
            </div>
            <div class="px-3.5 py-2">
              <div class="text-[11px] uppercase text-zinc-500">Baseline</div>
              <div class="font-mono font-semibold">{{ vs.baselineClassification }}</div>
            </div>
          </div>
        }

        <div class="flex flex-wrap items-center justify-between gap-3 text-xs">
          <input [ngModel]="search()" (ngModelChange)="search.set($event)" placeholder="Filter requirements by ID, project, or title..."
                 class="w-full sm:w-72 px-3 py-1.5 text-xs rounded-md border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900 text-zinc-900 dark:text-zinc-100" />
          <div class="flex flex-wrap items-center gap-3 text-zinc-500">
            @if (overview()?.autoSyncApprovedRequirements || overview()?.autoMarkReadyForAi) {
              <a routerLink="/settings/general"
                 class="px-2 py-0.5 rounded border border-emerald-300 dark:border-emerald-900 bg-emerald-50 dark:bg-emerald-950/30 text-emerald-700 dark:text-emerald-300 font-medium">
                Automation: {{ overview()?.automationMode }} ↗
              </a>
            }
            <a routerLink="/requirements/history" [queryParams]="selectedProjectId() ? { projectId: selectedProjectId() } : {}" class="underline hover:text-zinc-800 dark:hover:text-zinc-200">History ↗</a>
            <a routerLink="/control-center/projects" class="underline hover:text-zinc-800 dark:hover:text-zinc-200">Projects</a>
            <a routerLink="/settings/integrations" class="underline hover:text-zinc-800 dark:hover:text-zinc-200">Integrations</a>
          </div>
        </div>
      }

      <!-- Unified Approved Requirements Table -->
      <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-x-auto bg-white dark:bg-zinc-900/60">
        <div class="px-3.5 py-2 border-b border-zinc-200 dark:border-zinc-800 bg-zinc-50 dark:bg-zinc-900 flex items-center justify-between text-xs">
          <span class="font-semibold text-zinc-700 dark:text-zinc-200">Approved Requirements ({{ scopedPendingOnGitHub().length + filtered().length }})</span>
          <span class="text-[11px] text-zinc-500">Dry Run before Sync · Click row to inspect tickets & payload</span>
        </div>
        <table class="w-full text-left border-collapse text-xs">
          <thead class="border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-[11px]">
            <tr>
              <th class="px-3.5 py-2.5 font-medium">Requirement</th>
              <th class="px-3.5 py-2.5 font-medium">Project / Source</th>
              <th class="px-3.5 py-2.5 font-medium">Provenance</th>
              <th class="px-3.5 py-2.5 font-medium">Status</th>
              <th class="px-3.5 py-2.5 font-medium text-right">Tasks</th>
              <th class="px-3.5 py-2.5 font-medium text-right">Actions</th>
            </tr>
          </thead>
          <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
            @for (gh of scopedPendingOnGitHub(); track gh.gitHubPath) {
              <tr class="bg-amber-50/40 dark:bg-amber-950/10">
                <td class="px-3.5 py-2.5">
                  <div class="font-medium text-amber-900 dark:text-amber-200">New Approved File on GitHub</div>
                  <div class="text-[11px] font-mono text-zinc-500">{{ gh.requirementId }} · v{{ gh.version }}</div>
                </td>
                <td class="px-3.5 py-2.5 font-mono">
                  <span>{{ gh.projectId }} · </span>
                  <a [href]="gh.gitHubBlobUrl" target="_blank" rel="noopener noreferrer" class="underline text-sky-600 dark:text-sky-400">GitHub ↗</a>
                </td>
                <td class="px-3.5 py-2.5"><fc-status-badge status="Pending" label="Waiting on GitHub"></fc-status-badge></td>
                <td class="px-3.5 py-2.5"><fc-status-badge status="Ready for Review" label="Ready for Review"></fc-status-badge></td>
                <td class="px-3.5 py-2.5 text-right font-mono text-zinc-400">-</td>
                <td class="px-3.5 py-2.5 text-right font-mono text-zinc-400">Use Dry Run</td>
              </tr>
            }
            @for (r of filtered(); track r.id) {
              <tr class="hover:bg-zinc-50 dark:hover:bg-zinc-900/80 cursor-pointer" (click)="openDetail(r)">
                <td class="px-3.5 py-2.5">
                  <div class="font-medium text-zinc-900 dark:text-zinc-100">{{ r.title }}</div>
                  <div class="text-[11px] font-mono text-zinc-500">{{ r.requirementId }} · v{{ r.version }} · {{ r.schemaVersion }}</div>
                </td>
                <td class="px-3.5 py-2.5 font-mono">
                  <div><span>{{ r.projectId }}</span><span class="text-zinc-400"> · k-rev {{ r.knowledgeRevision }}</span></div>
                  @if (r.resolvedSourceRepository || r.sourceRepository) {
                    <div class="text-[11px] text-zinc-400 truncate max-w-[240px]">{{ r.resolvedSourceRepository || r.sourceRepository }}&#64;{{ (r.resolvedSourceCommit || r.sourceCommit || '').slice(0, 8) }}</div>
                  }
                </td>
                <td class="px-3.5 py-2.5">
                  <fc-status-badge [status]="r.provenanceVerified ? 'Ok' : 'Rejected'"
                                   [label]="r.publicationPrNumber ? ('PR #' + r.publicationPrNumber) : (r.publisherIdentity || 'Unverified')">
                  </fc-status-badge>
                </td>
                <td class="px-3.5 py-2.5">
                  <div class="flex flex-wrap items-center gap-1.5">
                    <fc-status-badge [status]="r.unifiedStatus || r.processingState" [label]="r.unifiedStatus || r.processingState"></fc-status-badge>
                    @if (r.reviewedDryRunFingerprint && r.unifiedStatus === 'Ready to Sync') {
                      <span class="text-[10px] font-mono text-emerald-600 dark:text-emerald-400">reviewed</span>
                    }
                  </div>
                </td>
                <td class="px-3.5 py-2.5 text-right font-mono">{{ r.taskCount }}</td>
                <td class="px-3.5 py-2.5 text-right space-x-1.5 whitespace-nowrap" (click)="$event.stopPropagation()">
                  <button type="button" (click)="dryRunOne(r)" [disabled]="busy()"
                          class="px-2 py-1 text-[11px] font-medium rounded border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800 disabled:opacity-50">
                    Dry Run
                  </button>
                  <button type="button" (click)="syncOne(r)" [disabled]="busy() || !canSyncRow(r)"
                          [title]="canSyncRow(r) ? 'Provision reviewed Jira plan' : 'Run Dry Run first (or complete project onboarding)'"
                          class="px-2 py-1 text-[11px] font-medium rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900 disabled:opacity-35">
                    Sync
                  </button>
                </td>
              </tr>
            }
            @if (scopedPendingOnGitHub().length === 0 && filtered().length === 0) {
              <tr><td colspan="6" class="px-3.5 py-6 text-center text-zinc-500">No approved requirements waiting on GitHub or recorded locally for this scope.</td></tr>
            }
          </tbody>
        </table>
      </div>

      <!-- Detail Inspection Drawer -->
      <fc-detail-drawer [open]="!!detail()" [title]="detail()?.requirement?.requirementId || ''" subtitle="Approved Requirement Inspection" widthClass="max-w-5xl" (close)="closeDetail()">
        @if (detail(); as d) {
          <div class="space-y-4 text-sm">
            <div class="p-3.5 rounded-lg border border-zinc-200 dark:border-zinc-800 space-y-1.5 font-mono text-xs">
              <div><span class="text-zinc-500">Unified Status:</span> {{ d.requirement.unifiedStatus || d.requirement.processingState }}</div>
              <div><span class="text-zinc-500">Payload SHA-256:</span> {{ d.requirement.payloadHash }}</div>
              @if (d.requirement.resolvedSourceRepository || d.requirement.sourceRepository) {
                <div><span class="text-zinc-500">Target Source Pin:</span> {{ d.requirement.resolvedSourceRepository || d.requirement.sourceRepository }}&#64;{{ d.requirement.resolvedSourceBranch || d.requirement.sourceBranch || 'main' }} ({{ (d.requirement.resolvedSourceCommit || d.requirement.sourceCommit || 'unresolved').slice(0, 12) }})</div>
              }
              @if (d.requirement.reviewedDryRunFingerprint) {
                <div><span class="text-zinc-500">Reviewed Fingerprint:</span> {{ d.requirement.reviewedDryRunFingerprint }}</div>
              }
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
            @if (ticketRows(d).length > 0) {
              <div class="space-y-2.5">
                <div class="flex flex-wrap items-center justify-between gap-2">
                  <div>
                    <div class="font-semibold text-xs uppercase tracking-wider text-zinc-500">
                      Jira Tickets &amp; Ready-for-AI Gate ({{ eligibleTicketCount(d) }} Todo eligible)
                    </div>
                    <div class="text-[11px] text-zinc-500">
                      Only <strong>{{ d.expectedTodoStatus || 'To Do' }}</strong> tickets without existing AI work or <code>{{ d.readyForAiLabel || 'ready-for-ai' }}</code> label can be selected.
                    </div>
                  </div>
                  <div class="flex flex-wrap items-center gap-1.5 text-xs">
                    <button type="button" (click)="selectAllEligible(d)"
                            [disabled]="busy() || eligibleTicketCount(d) === 0"
                            class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800 disabled:opacity-40">
                      Select Eligible ({{ eligibleTicketCount(d) }})
                    </button>
                    <button type="button" (click)="clearIssueSelection()"
                            [disabled]="busy() || selectedIssueKeys().length === 0"
                            class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800 disabled:opacity-40">
                      Clear
                    </button>
                    <button type="button" (click)="refreshDetail(d.requirement.id)"
                            [disabled]="busy()"
                            class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800 disabled:opacity-40">
                      Refresh
                    </button>
                    <button type="button" (click)="applyReadyForAi(d.requirement.id)"
                            [disabled]="busy() || selectedIssueKeys().length === 0"
                            class="px-2.5 py-1 rounded bg-emerald-600 text-white hover:bg-emerald-700 font-medium disabled:opacity-40">
                      {{ busyAction() === 'ready-for-ai' ? 'Applying...' : ('Mark Ready for AI (' + selectedIssueKeys().length + ')') }}
                    </button>
                  </div>
                </div>

                @if (readyFeedback(); as rf) {
                  <div class="p-2.5 rounded border text-xs"
                       [class]="rf.ok
                         ? 'border-emerald-200 bg-emerald-50 text-emerald-800 dark:border-emerald-900 dark:bg-emerald-950/40 dark:text-emerald-300'
                         : 'border-rose-200 bg-rose-50 text-rose-800 dark:border-rose-900 dark:bg-rose-950/40 dark:text-rose-300'">
                    {{ rf.text }}
                  </div>
                }

                <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
                  <div class="overflow-x-auto">
                    <table class="w-full text-left border-collapse text-xs">
                      <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-[11px]">
                        <tr>
                          <th class="px-3 py-2 w-8">
                            <input type="checkbox"
                                   [disabled]="busy() || eligibleTicketCount(d) === 0"
                                   [checked]="eligibleTicketCount(d) > 0 && selectedIssueKeys().length === eligibleTicketCount(d)"
                                   (change)="toggleAllEligible(d)"
                                   title="Select / deselect all eligible Todo tickets"
                                   class="rounded border-zinc-300 dark:border-zinc-700 text-emerald-600 focus:ring-emerald-500 disabled:opacity-40" />
                          </th>
                          <th class="px-2 py-2 w-10 font-mono">#</th>
                          <th class="px-3 py-2 font-medium whitespace-nowrap">
                            <button type="button" (click)="setTicketSort('jira')" class="inline-flex items-center gap-1 hover:text-zinc-900 dark:hover:text-zinc-100 uppercase">
                              Jira Key <span>{{ sortArrow('jira') }}</span>
                            </button>
                          </th>
                          <th class="px-3 py-2 font-medium whitespace-nowrap">
                            <button type="button" (click)="setTicketSort('task')" class="inline-flex items-center gap-1 hover:text-zinc-900 dark:hover:text-zinc-100 uppercase">
                              Task ID <span>{{ sortArrow('task') }}</span>
                            </button>
                          </th>
                          <th class="px-3 py-2 font-medium">Summary</th>
                          <th class="px-3 py-2 font-medium whitespace-nowrap">
                            <button type="button" (click)="setTicketSort('status')" class="inline-flex items-center gap-1 hover:text-zinc-900 dark:hover:text-zinc-100 uppercase">
                              Jira Status <span>{{ sortArrow('status') }}</span>
                            </button>
                          </th>
                          <th class="px-3 py-2 font-medium whitespace-nowrap text-right">
                            <button type="button" (click)="setTicketSort('gate')" class="inline-flex items-center gap-1 hover:text-zinc-900 dark:hover:text-zinc-100 uppercase">
                              AI / Gate <span>{{ sortArrow('gate') }}</span>
                            </button>
                          </th>
                        </tr>
                      </thead>
                      <tbody class="divide-y divide-zinc-100 dark:divide-zinc-800">
                        @for (t of sortedTicketRows(d); track t.jiraIssueKey; let idx = $index) {
                          <tr class="transition-colors"
                              [class.cursor-pointer]="t.eligibleForReadyForAi"
                              [class.hover:bg-zinc-50]="t.eligibleForReadyForAi"
                              [class.dark:hover:bg-zinc-900]="t.eligibleForReadyForAi"
                              [class.opacity-65]="!t.eligibleForReadyForAi"
                              (click)="t.eligibleForReadyForAi && !busy() && toggleIssueSelection(t.jiraIssueKey)">
                            <td class="px-3 py-2" (click)="$event.stopPropagation()">
                              <input type="checkbox"
                                     [disabled]="!t.eligibleForReadyForAi || busy()"
                                     [checked]="isSelectedIssue(t.jiraIssueKey)"
                                     (change)="toggleIssueSelection(t.jiraIssueKey)"
                                     class="rounded border-zinc-300 dark:border-zinc-700 text-emerald-600 focus:ring-emerald-500 disabled:opacity-40" />
                            </td>
                            <td class="px-2 py-2 font-mono text-[11px] text-zinc-400">{{ idx + 1 }}</td>
                            <td class="px-3 py-2 font-mono whitespace-nowrap" (click)="$event.stopPropagation()">
                              <a [href]="t.jiraBrowseUrl" target="_blank" rel="noopener noreferrer"
                                 class="underline text-sky-600 dark:text-sky-400 font-medium">{{ t.jiraIssueKey }} ↗</a>
                            </td>
                            <td class="px-3 py-2 font-mono whitespace-nowrap text-zinc-700 dark:text-zinc-300">{{ t.taskId }}</td>
                            <td class="px-3 py-2 text-zinc-700 dark:text-zinc-300 max-w-md truncate" [title]="t.summary || ''">{{ t.summary || '—' }}</td>
                            <td class="px-3 py-2 whitespace-nowrap"><fc-status-badge [status]="t.jiraStatus || t.initialStatus"></fc-status-badge></td>
                            <td class="px-3 py-2 whitespace-nowrap text-right">
                              @if (t.readyForAiAlreadyApplied) {
                                <fc-status-badge status="ready-for-ai"></fc-status-badge>
                              } @else if (t.hasAiActivity && t.aiExecutionStatus) {
                                <fc-status-badge [status]="t.aiExecutionStatus" [label]="'AI: ' + t.aiExecutionStatus"></fc-status-badge>
                              } @else if (t.eligibleForReadyForAi) {
                                <span class="px-2 py-0.5 rounded bg-emerald-50 text-emerald-700 dark:bg-emerald-950/50 dark:text-emerald-300 text-[11px] font-mono">Ready to Select</span>
                              } @else if (t.eligibilityReason) {
                                <span class="text-[11px] text-zinc-500">{{ t.eligibilityReason }}</span>
                              }
                            </td>
                          </tr>
                        }
                      </tbody>
                    </table>
                  </div>
                </div>
              </div>
            }
            @if (d.events?.length > 0) {
              <div>
                <div class="font-semibold text-xs uppercase tracking-wider text-zinc-500 mb-1.5">Reconciliation &amp; Audit History ({{ d.events.length }})</div>
                <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg max-h-56 overflow-y-auto divide-y divide-zinc-200 dark:divide-zinc-800 bg-white dark:bg-zinc-900/60 text-xs">
                  @for (ev of d.events; track ev.id) {
                    <div class="px-3 py-2 flex flex-wrap items-center justify-between gap-2">
                      <div class="flex flex-wrap items-center gap-2">
                        <span class="font-mono text-[11px] text-zinc-400">v{{ ev.requirementVersion }}</span>
                        <span class="font-mono text-[11px] font-medium">{{ ev.eventType }}</span>
                        <fc-status-badge [status]="ev.state === 'Succeeded' ? 'Completed' : ev.state"></fc-status-badge>
                        <span class="text-zinc-700 dark:text-zinc-300">{{ ev.message }}</span>
                      </div>
                      <span class="font-mono text-[11px] text-zinc-400">{{ ev.createdAtUtc | date:'short' }}</span>
                    </div>
                  }
                </div>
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
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private sub?: Subscription;
  private qSub?: Subscription;

  readonly overview = signal<any>(null);
  readonly items = signal<IncomingRequirementDto[]>([]);
  readonly projectsList = signal<ProjectConfigView[]>([]);
  readonly jiraMappings = signal<JiraMappingDto[]>([]);
  readonly discoveryData = signal<any>(null);
  readonly selectedProjectId = signal('');
  readonly discoverError = signal('');
  readonly detail = signal<any>(null);
  readonly selectedIssueMap = signal<Record<string, boolean>>({});
  readonly readyFeedback = signal<{ ok: boolean; text: string } | null>(null);
  readonly ticketSortBy = signal<'jira' | 'task' | 'status' | 'gate'>('jira');
  readonly ticketSortAsc = signal(true);
  readonly selectedIssueKeys = computed(() =>
    Object.entries(this.selectedIssueMap()).filter(([, v]) => v).map(([k]) => k)
  );
  readonly syncReport = signal<any>(null);
  readonly expandedTickets = signal<Record<string, boolean>>({});
  readonly busy = signal(false);
  readonly busyAction = signal<string | null>(null);
  readonly feedback = signal<{ ok: boolean; text: string } | null>(null);
  readonly search = signal('');
  private loadingInFlight = false;

  readonly projectTabs = computed(() => {
    const map = new Map<string, { projectId: string; jiraKey: string | null; reqCount: number; waitingGhCount: number }>();
    const ensure = (pid: string) => {
      const k = pid.trim().toLowerCase();
      if (!k) return null;
      let cur = map.get(k);
      if (!cur) {
        cur = { projectId: k, jiraKey: null, reqCount: 0, waitingGhCount: 0 };
        map.set(k, cur);
      }
      return cur;
    };
    for (const p of this.projectsList()) {
      const row = ensure(p.project.knowledgeProjectId || p.project.name);
      if (row && p.project.projectKey) row.jiraKey = p.project.projectKey;
    }
    for (const m of this.jiraMappings()) {
      const row = ensure(m.projectId);
      if (row && m.jiraProjectKey) row.jiraKey = m.jiraProjectKey;
    }
    for (const dp of (this.discoveryData()?.projects || [])) {
      ensure(dp.projectId);
    }
    for (const gh of (this.discoveryData()?.approvedOnGitHub || [])) {
      const row = ensure(gh.projectId);
      if (row && !gh.syncedLocally) row.waitingGhCount++;
    }
    for (const r of this.items()) {
      const row = ensure(r.projectId);
      if (row) row.reqCount++;
    }
    return Array.from(map.values()).sort((a, b) => a.projectId.localeCompare(b.projectId));
  });

  readonly selectedProjectContext = computed(() => {
    const pid = this.selectedProjectId();
    if (!pid) return null;
    const localProject = this.projectsList().find(p =>
      (p.project.knowledgeProjectId || p.project.name).toLowerCase() === pid) || null;
    const mapping = this.jiraMappings().find(m => m.projectId.toLowerCase() === pid) || null;
    const outbox = (this.discoveryData()?.metadataOutbox || []).find((o: any) => o.projectId.toLowerCase() === pid) || null;
    return { projectId: pid, localProject, mapping, outbox };
  });

  readonly selectedVersionSummary = computed(() => {
    const pid = this.selectedProjectId();
    const list: any[] = this.overview()?.projectSummaries || [];
    if (pid) {
      return list.find(s => (s.projectId || '').toLowerCase() === pid) || null;
    }
    return null;
  });

  readonly scopedItems = computed(() => {
    const pid = this.selectedProjectId();
    return this.items().filter(i => !pid || i.projectId.toLowerCase() === pid);
  });

  readonly scopedPendingOnGitHub = computed(() => {
    const pid = this.selectedProjectId();
    const q = this.search().toLowerCase();
    const list: any[] = this.discoveryData()?.approvedOnGitHub || [];
    return list.filter(x =>
      !x.syncedLocally &&
      (!pid || x.projectId.toLowerCase() === pid) &&
      (!q || x.requirementId.toLowerCase().includes(q) || x.projectId.toLowerCase().includes(q))
    );
  });

  readonly scopedCounts = computed(() => {
    const list = this.scopedItems();
    const completed = list.filter(r => (r.unifiedStatus || r.processingState) === 'Synced' || r.processingState === 'Completed').length;
    const blocked = list.filter(r => ['Blocked', 'Failed'].includes(r.unifiedStatus || '') || ['Rejected', 'Blocked', 'ManualInterventionRequired'].includes(r.processingState)).length;
    const pending = list.length - completed - blocked;
    return { pending, completed, blocked };
  });

  readonly filtered = computed(() => {
    const q = this.search().toLowerCase();
    return this.scopedItems().filter(i => !q ||
      i.requirementId.toLowerCase().includes(q) ||
      i.projectId.toLowerCase().includes(q) ||
      i.title.toLowerCase().includes(q));
  });

  ngOnInit() {
    this.qSub = this.route.queryParamMap.subscribe(async q => {
      const pid = (q.get('projectId') || '').trim().toLowerCase();
      const dryRunReq = q.get('dryRunReq');
      this.selectedProjectId.set(pid);
      await this.load(false);
      if (dryRunReq) {
        const match = this.items().find(x =>
          x.requirementId.toLowerCase() === dryRunReq.toLowerCase() || x.id.toLowerCase() === dryRunReq.toLowerCase());
        if (match) await this.dryRunOne(match);
      }
    });
    this.sub = this.realtime.events$.subscribe(e => {
      if (e.name.startsWith('requirements')) this.load(false);
    });
  }

  ngOnDestroy() {
    this.sub?.unsubscribe();
    this.qSub?.unsubscribe();
  }

  selectProject(pid: string) {
    this.syncReport.set(null);
    this.router.navigate([], {
      relativeTo: this.route,
      queryParams: { projectId: pid || null, dryRunReq: null },
      queryParamsHandling: 'merge',
      replaceUrl: true
    });
  }

  async load(testConnections = false, refreshGitHub = false) {
    if (this.loadingInFlight && !testConnections && !refreshGitHub) return;
    this.loadingInFlight = true;
    this.discoverError.set('');
    try {
      const [o, list, onb, projects, mappings] = await Promise.all([
        this.api.getRequirementOverview(testConnections),
        this.api.listIncomingRequirements(),
        this.api.discoverOnboarding(refreshGitHub).catch((e: any) => {
          this.discoverError.set(e?.error?.error || e?.message || 'Request failed');
          return null;
        }),
        this.api.listProjects().catch(() => []),
        this.api.listJiraMappings().catch(() => [])
      ]);
      this.overview.set(o);
      this.items.set(list);
      this.projectsList.set(projects);
      this.jiraMappings.set(mappings);
      this.discoveryData.set(onb);
    } finally {
      this.loadingInFlight = false;
    }
  }

  canSyncRow(r: IncomingRequirementDto): boolean {
    const st = r.unifiedStatus || r.processingState;
    if (st === 'Synced' || st === 'Completed' || st === 'Awaiting Onboarding' || st === 'Blocked') return false;
    return !!r.reviewedDryRunFingerprint && st === 'Ready to Sync';
  }

  async dryRunOne(r: IncomingRequirementDto) {
    this.busy.set(true);
    this.busyAction.set('dry-run');
    try {
      const rep = await this.api.dryRunIncomingRequirement(r.id);
      this.syncReport.set(rep);
      await this.load(false, false);
      const preview = rep.previews?.[0];
      this.feedback.set({
        ok: !!rep.success,
        text: `Dry Run (${r.requirementId}): ${preview?.unifiedStatus || preview?.overallState || 'Validated'} · ${rep.plannedJiraTicketsCount ?? 0} planned ticket(s).`
      });
    } catch (e: any) {
      this.feedback.set({ ok: false, text: e?.error?.error || e?.message || 'Dry run failed.' });
    } finally {
      this.busy.set(false);
      this.busyAction.set(null);
    }
  }

  async syncOne(r: IncomingRequirementDto) {
    this.busy.set(true);
    this.busyAction.set('sync');
    try {
      const rep = await this.api.syncIncomingRequirement(r.id);
      this.syncReport.set(rep);
      await this.load(false, true);
      this.feedback.set({
        ok: !!rep.success,
        text: `Sync (${r.requirementId}) done: created ${rep.createdCount ?? 0}, already provisioned ${rep.alreadyProvisionedCount ?? 0}, reconciled ${rep.reconciledCount ?? 0}, failed ${rep.failedCount ?? 0}.`
      });
    } catch (e: any) {
      this.feedback.set({ ok: false, text: e?.error?.error || e?.message || 'Sync failed.' });
    } finally {
      this.busy.set(false);
      this.busyAction.set(null);
    }
  }

  async syncFromPreview(p: any) {
    const match = this.items().find(x =>
      x.requirementId === p.requirementId && x.version === p.version);
    if (match) {
      await this.syncOne(match);
    } else if (p.requirementId) {
      this.busy.set(true);
      this.busyAction.set('sync');
      try {
        const rep = await this.api.triggerRequirementSync(false, p.projectId || null, p.requirementId);
        this.syncReport.set(rep);
        await this.load(false, true);
        this.feedback.set({ ok: !!rep.success, text: `Sync (${p.requirementId}) done: created ${rep.createdCount ?? 0}, failed ${rep.failedCount ?? 0}.` });
      } catch (e: any) {
        this.feedback.set({ ok: false, text: e?.error?.error || e?.message || 'Sync failed.' });
      } finally {
        this.busy.set(false);
        this.busyAction.set(null);
      }
    }
  }

  async refreshGitHub() {
    this.busy.set(true);
    this.busyAction.set('refresh');
    try {
      await this.load(false, true);
      const pending = this.scopedPendingOnGitHub().length;
      const scope = this.selectedProjectId() || 'All Projects';
      this.feedback.set({ ok: true, text: `GitHub discovery refreshed (${scope}): ${pending} waiting on GitHub, ${this.scopedCounts().completed} synced.` });
    } catch (e: any) {
      this.feedback.set({ ok: false, text: e?.error?.error || e?.message || 'GitHub refresh failed.' });
    } finally {
      this.busy.set(false);
      this.busyAction.set(null);
    }
  }

  async testJira() {
    this.busy.set(true);
    this.busyAction.set('test-jira');
    try {
      await this.load(true, false);
      const o = this.overview();
      this.feedback.set({ ok: !!o?.jiraConnected, text: `Jira check: ${o?.jiraConnectionDetail || 'Unknown'}` });
    } catch (e: any) {
      this.feedback.set({ ok: false, text: e?.error?.error || e?.message || 'Jira check failed.' });
    } finally {
      this.busy.set(false);
      this.busyAction.set(null);
    }
  }

  async openDetail(r: IncomingRequirementDto) {
    this.selectedIssueMap.set({});
    this.readyFeedback.set(null);
    this.detail.set(await this.api.getIncomingRequirementDetail(r.id));
  }

  closeDetail() {
    this.detail.set(null);
    this.selectedIssueMap.set({});
    this.readyFeedback.set(null);
  }

  async refreshDetail(id: string) {
    this.busy.set(true);
    this.busyAction.set('refresh-detail');
    try {
      const d = await this.api.getIncomingRequirementDetail(id);
      this.detail.set(d);
      const allowed = new Set(this.ticketRows(d).filter((t: any) => t.eligibleForReadyForAi).map((t: any) => t.jiraIssueKey));
      this.selectedIssueMap.update(curr => {
        const next: Record<string, boolean> = {};
        for (const [k, v] of Object.entries(curr)) {
          if (v && allowed.has(k)) next[k] = true;
        }
        return next;
      });
    } finally {
      this.busy.set(false);
      this.busyAction.set(null);
    }
  }

  ticketRows(d: any): any[] {
    if (d?.ticketStates?.length > 0) return d.ticketStates;
    return (d?.jiraTickets || []).map((t: any) => ({
      ...t,
      jiraStatus: t.initialStatus,
      labels: [],
      eligibleForReadyForAi: false,
      readyForAiAlreadyApplied: false,
      hasAiActivity: false,
      eligibilityReason: 'Live Jira check pending'
    }));
  }

  sortedTicketRows(d: any): any[] {
    const rows = [...this.ticketRows(d)];
    const by = this.ticketSortBy();
    const dir = this.ticketSortAsc() ? 1 : -1;
    return rows.sort((a, b) => {
      if (by === 'jira') {
        return (this.trailingNumber(a.jiraIssueKey) - this.trailingNumber(b.jiraIssueKey)) * dir ||
          String(a.jiraIssueKey).localeCompare(String(b.jiraIssueKey)) * dir;
      }
      if (by === 'task') {
        if (a.taskId === '__EPIC__') return -1 * dir;
        if (b.taskId === '__EPIC__') return 1 * dir;
        return (this.trailingNumber(a.taskId) - this.trailingNumber(b.taskId)) * dir ||
          String(a.taskId).localeCompare(String(b.taskId)) * dir;
      }
      if (by === 'status') {
        return String(a.jiraStatus || '').localeCompare(String(b.jiraStatus || '')) * dir ||
          (this.trailingNumber(a.jiraIssueKey) - this.trailingNumber(b.jiraIssueKey));
      }
      const gateRank = (t: any) => t.eligibleForReadyForAi ? 0 : (t.readyForAiAlreadyApplied ? 1 : 2);
      return (gateRank(a) - gateRank(b)) * dir ||
        (this.trailingNumber(a.jiraIssueKey) - this.trailingNumber(b.jiraIssueKey));
    });
  }

  setTicketSort(col: 'jira' | 'task' | 'status' | 'gate') {
    if (this.ticketSortBy() === col) {
      this.ticketSortAsc.set(!this.ticketSortAsc());
    } else {
      this.ticketSortBy.set(col);
      this.ticketSortAsc.set(true);
    }
  }

  sortArrow(col: 'jira' | 'task' | 'status' | 'gate'): string {
    if (this.ticketSortBy() !== col) return '↕';
    return this.ticketSortAsc() ? '↑' : '↓';
  }

  private trailingNumber(val: string | null | undefined): number {
    const m = /(\d+)$/.exec(val || '');
    return m ? Number(m[1]) : Number.MAX_SAFE_INTEGER;
  }

  toggleAllEligible(d: any) {
    if (this.eligibleTicketCount(d) > 0 && this.selectedIssueKeys().length === this.eligibleTicketCount(d)) {
      this.clearIssueSelection();
    } else {
      this.selectAllEligible(d);
    }
  }

  eligibleTicketCount(d: any): number {
    return this.ticketRows(d).filter((t: any) => t.eligibleForReadyForAi).length;
  }

  isSelectedIssue(issueKey: string): boolean {
    return !!this.selectedIssueMap()[issueKey];
  }

  toggleIssueSelection(issueKey: string) {
    this.selectedIssueMap.update(curr => ({ ...curr, [issueKey]: !curr[issueKey] }));
  }

  selectAllEligible(d: any) {
    const next: Record<string, boolean> = {};
    for (const t of this.ticketRows(d)) {
      if (t.eligibleForReadyForAi) next[t.jiraIssueKey] = true;
    }
    this.selectedIssueMap.set(next);
  }

  clearIssueSelection() {
    this.selectedIssueMap.set({});
  }

  async applyReadyForAi(id: string) {
    const keys = this.selectedIssueKeys();
    if (keys.length === 0) return;
    this.busy.set(true);
    this.busyAction.set('ready-for-ai');
    this.readyFeedback.set(null);
    try {
      const res = await this.api.markRequirementTicketsReadyForAi(id, keys);
      if (res?.detail) {
        this.detail.set(res.detail);
      }
      this.selectedIssueMap.set({});
      this.readyFeedback.set({ ok: !!res?.success, text: res?.message || 'Updated Jira tickets.' });
    } catch (e: any) {
      this.readyFeedback.set({ ok: false, text: e?.error?.error || e?.message || 'Failed applying ready-for-ai.' });
    } finally {
      this.busy.set(false);
      this.busyAction.set(null);
    }
  }

  async runSync(validateOnly: boolean) {
    this.busy.set(true);
    this.busyAction.set(validateOnly ? 'dry-run' : 'sync');
    try {
      const pid = this.selectedProjectId() || null;
      const rep = await this.api.triggerRequirementSync(validateOnly, pid);
      this.syncReport.set(rep);
      await this.load(false, true);
      const scope = pid || 'all projects';
      const summary = validateOnly
        ? `Dry Run (${scope}) done: scanned ${rep.filesScanned}, validated ${rep.validatedCount}, planned tickets ${rep.plannedJiraTicketsCount ?? 0}.`
        : `Sync (${scope}) done: created ${rep.createdCount ?? 0}, already provisioned ${rep.alreadyProvisionedCount ?? 0}, reconciled ${rep.reconciledCount ?? 0}, failed ${rep.failedCount ?? 0}.`;
      this.feedback.set({ ok: !!rep.success, text: summary });
    } catch (e: any) {
      this.feedback.set({ ok: false, text: e?.error?.error || e?.message || 'Operation failed.' });
    } finally {
      this.busy.set(false);
      this.busyAction.set(null);
    }
  }

  async retry() {
    this.busy.set(true);
    this.busyAction.set('retry');
    try {
      const pid = this.selectedProjectId() || null;
      const rep = await this.api.retryEligibleRequirements(pid);
      this.syncReport.set(rep);
      await this.load(false, true);
      this.feedback.set({ ok: !!rep.success, text: `Retry (${pid || 'all projects'}) done: checked ${rep.filesScanned}, provisioned ${rep.provisionedCount}, failed ${rep.rejectedOrBlockedCount}.` });
    } catch (e: any) {
      this.feedback.set({ ok: false, text: e?.error?.error || e?.message || 'Retry failed.' });
    } finally {
      this.busy.set(false);
      this.busyAction.set(null);
    }
  }

  async toggleSync(enabled: boolean) {
    this.busy.set(true);
    this.busyAction.set('toggle');
    try {
      if (enabled) await this.api.resumeRequirementSync();
      else await this.api.pauseRequirementSync();
      await this.load(false, false);
      this.feedback.set({ ok: true, text: enabled ? 'Automatic GitHub polling resumed.' : 'Automatic GitHub polling paused (safe mode).' });
    } catch (e: any) {
      this.feedback.set({ ok: false, text: e?.error?.error || e?.message || 'Failed updating polling mode.' });
    } finally {
      this.busy.set(false);
      this.busyAction.set(null);
    }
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
