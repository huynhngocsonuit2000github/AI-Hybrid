import { Component, EventEmitter, Input, OnChanges, Output, SimpleChanges, inject, signal } from '@angular/core';
import { DatePipe } from '@angular/common';
import {
  QualityGateItemDto,
  TaskExecutionDto,
  TaskQualityBundleDto,
  TicketExecutionGroup,
  VisualQaScreenshotItemDto
} from '../core/models';
import { ApiService } from '../core/api.service';
import { DetailDrawerComponent } from './detail-drawer.component';
import { StatusBadgeComponent } from './status-badge.component';

@Component({
  selector: 'fc-ticket-audit-drawer',
  standalone: true,
  imports: [DatePipe, DetailDrawerComponent, StatusBadgeComponent],
  template: `
    <fc-detail-drawer
      [open]="!!ticket"
      [title]="(ticket?.issueKey || '') + ' — ' + (quality()?.pipelineStage || ticket?.delivery?.pipelineStage || ticket?.latestStatus || '')"
      subtitle="Quality Gates, Visual QA Screenshots, Review Findings &amp; Retry History"
      (close)="onClose()">
      @if (ticket; as t) {
        <div class="space-y-5 text-xs">
          <!-- Ticket, Canonical Pipeline Stage & PR Summary -->
          <div class="grid grid-cols-2 gap-2.5 p-3 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-zinc-50/70 dark:bg-zinc-900/50 font-mono text-[11px]">
            <div>
              <span class="text-zinc-500">Pipeline Stage:</span>
              <span class="ml-1.5"><fc-status-badge [status]="quality()?.pipelineStage || t.delivery?.pipelineStage || t.latestStatus"></fc-status-badge></span>
            </div>
            <div>
              <span class="text-zinc-500">Gate Decision:</span>
              @if (quality()?.latestGateRun?.overallDecision || t.delivery?.latestGateDecision; as dec) {
                <span class="ml-1.5"><fc-status-badge [status]="dec"></fc-status-badge></span>
              } @else {
                <span class="ml-1.5 text-zinc-400">pending</span>
              }
            </div>
            <div>
              <span class="text-zinc-500">PR / Review Verdict:</span>
              <span class="ml-1.5"><fc-status-badge [status]="t.latestStatus"></fc-status-badge></span>
              @if (t.latestVerdict) {
                <span class="ml-1"><fc-status-badge [status]="t.latestVerdict"></fc-status-badge></span>
              }
            </div>
            <div>
              <span class="text-zinc-500">Retry Budget:</span>
              <span class="ml-1 font-semibold">{{ quality()?.retryCount ?? t.delivery?.retryCount ?? 0 }} / {{ quality()?.maxRetryLimit ?? t.delivery?.maxRetryLimit ?? 4 }}</span>
            </div>
            <div><span class="text-zinc-500">Branch:</span> {{ t.branch || 'pending' }}</div>
            <div><span class="text-zinc-500">Worker:</span> {{ t.workerName || 'Unassigned' }} / {{ t.provider }}</div>
            @if (t.prUrl) {
              <div class="col-span-2">
                <span class="text-zinc-500">PR Link:</span>
                <a [href]="t.prUrl" target="_blank" rel="noopener noreferrer" class="underline text-sky-600 dark:text-sky-400"> PR #{{ t.prNumber }} — {{ t.prUrl }} ↗</a>
              </div>
            }
            @if (quality()?.blockedReason || t.delivery?.blockedReason; as blk) {
              <div class="col-span-2 p-2 rounded border border-rose-200 dark:border-rose-900 bg-rose-50 dark:bg-rose-950/40 text-rose-700 dark:text-rose-300">
                <strong>Blocker:</strong> {{ blk }}
              </div>
            }
            <div class="col-span-2 flex flex-wrap gap-2 pt-1">
              <button type="button" (click)="evaluateNow()" [disabled]="busy()"
                      class="px-2.5 py-1 rounded border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800 disabled:opacity-50">
                Evaluate Quality Gates
              </button>
              @if (t.prNumber) {
                <button type="button" (click)="runVisualQaNow()" [disabled]="busy()"
                        class="px-2.5 py-1 rounded border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800 disabled:opacity-50">
                  Run Visual QA
                </button>
              }
              <button type="button" (click)="reopenTaskNow()" [disabled]="busy()"
                      class="px-2.5 py-1 rounded border border-amber-300 dark:border-amber-800 text-amber-800 dark:text-amber-300 hover:bg-amber-50 dark:hover:bg-amber-950/40 disabled:opacity-50">
                Reopen for Rework
              </button>
            </div>
            @if (actionMsg()) {
              <div class="col-span-2 text-sky-700 dark:text-sky-300">{{ actionMsg() }}</div>
            }
          </div>

          <!-- Mandatory Programmatic Quality Gates -->
          @if (parsedGates().length > 0) {
            <div>
              <div class="flex items-center justify-between mb-2">
                <span class="font-semibold text-zinc-700 dark:text-zinc-300">Mandatory Quality Gates ({{ parsedGates().length }})</span>
                @if (quality()?.latestGateRun; as gr) {
                  <span class="font-mono text-[10px] text-zinc-400">
                    head={{ gr.headSha.slice(0, 8) }} · req={{ gr.requirementId }}@if (gr.isStale) { · <strong class="text-amber-500">STALE</strong> }
                  </span>
                }
              </div>
              <div class="grid grid-cols-1 gap-2">
                @for (g of parsedGates(); track g.gateName) {
                  <div class="p-2.5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/50 space-y-1">
                    <div class="flex items-center justify-between gap-2">
                      <span class="font-mono font-medium text-[11px]">{{ g.gateName }}</span>
                      <div class="flex items-center gap-1.5">
                        @if (g.mandatory) {
                          <span class="text-[10px] px-1 py-0.5 rounded bg-zinc-100 dark:bg-zinc-800 text-zinc-500">Mandatory</span>
                        }
                        <fc-status-badge [status]="g.status"></fc-status-badge>
                      </div>
                    </div>
                    <div class="text-[11px] text-zinc-600 dark:text-zinc-300">{{ g.summary }}</div>
                  </div>
                }
              </div>
            </div>
          }

          <!-- Persisted Review Findings -->
          @if ((quality()?.reviewFindings?.length || 0) > 0) {
            <div>
              <div class="font-semibold mb-2 text-zinc-700 dark:text-zinc-300">Persisted Review Findings ({{ quality()!.reviewFindings.length }})</div>
              <div class="rounded-lg border border-zinc-200 dark:border-zinc-800 divide-y divide-zinc-200 dark:divide-zinc-800 overflow-hidden">
                @for (f of quality()!.reviewFindings; track f.id) {
                  <div class="p-2.5 bg-white dark:bg-zinc-900/50 space-y-1">
                    <div class="flex flex-wrap items-center justify-between gap-1.5 font-mono text-[11px]">
                      <div>
                        <span class="font-semibold">{{ f.findingCode }}</span>
                        <span class="text-zinc-400"> · R{{ f.reviewRound }} · {{ f.severity }}</span>
                      </div>
                      <fc-status-badge [status]="f.resolutionStatus"></fc-status-badge>
                    </div>
                    <div class="font-medium text-zinc-800 dark:text-zinc-200">{{ f.title }}</div>
                    <div class="text-[11px] text-zinc-500">AC: {{ f.acceptanceCriterion }}</div>
                    <div class="text-[11px] text-zinc-600 dark:text-zinc-300">{{ f.summary }}</div>
                    <div class="text-[10px] font-mono text-zinc-500">Evidence: {{ f.evidence }}</div>
                    @if (f.verificationResult) {
                      <div class="text-[11px] text-emerald-700 dark:text-emerald-300 bg-emerald-50/70 dark:bg-emerald-950/30 p-1.5 rounded">
                        Verified: {{ f.verificationResult }}
                      </div>
                    }
                  </div>
                }
              </div>
            </div>
          }

          <!-- Approved Immutable UI/UX Design Artifact -->
          @if (quality()?.designArtifact; as des) {
            <div class="space-y-1.5">
              <div class="flex items-center justify-between">
                <span class="font-semibold text-zinc-700 dark:text-zinc-300">Approved Design Reference</span>
                <fc-status-badge [status]="des.artifactSource"></fc-status-badge>
              </div>
              <div class="p-2.5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/50 text-[11px] space-y-1">
                <div class="font-mono text-zinc-600 dark:text-zinc-300">
                  {{ des.brandName }} · archetype={{ des.appArchetype }} · framework={{ des.uiFrameworkHint }}
                </div>
                <div class="font-mono text-[10px] text-zinc-500">
                  id={{ des.id }} · spec={{ des.designSpecSha256.slice(0, 12) }} · ref={{ des.referenceHtmlSha256.slice(0, 12) }}
                </div>
                @if (des.previewUrl) {
                  <div>
                    <a [href]="des.previewUrl" target="_blank" rel="noopener noreferrer" class="underline text-sky-600 dark:text-sky-400">
                      Open Approved Interactive Reference HTML ↗
                    </a>
                  </div>
                }
              </div>
            </div>
          }

          <!-- Visual QA Verification & Real Screenshots -->
          @if (quality()?.latestVisualQa; as vqa) {
            <div class="space-y-2">
              <div class="flex items-center justify-between">
                <span class="font-semibold text-zinc-700 dark:text-zinc-300">Visual QA ({{ vqa.passedCases }}/{{ vqa.totalCases }} cases)</span>
                <fc-status-badge [status]="vqa.isStale ? 'Stale' : vqa.status"></fc-status-badge>
              </div>
              <div class="p-2.5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/50 text-[11px] space-y-1.5">
                <div class="font-mono text-zinc-500">
                  Target: {{ vqa.targetName }} · Reviewer: {{ vqa.reviewerId }} (independent={{ vqa.independentReview }})
                </div>
                @if (vqa.summary) {
                  <div>{{ vqa.summary }}</div>
                }
                @if (parsedDeviations().length > 0) {
                  <div class="space-y-1 pt-1">
                    @for (dev of parsedDeviations(); track dev.detail) {
                      <div class="p-1.5 rounded border border-rose-200 dark:border-rose-900 bg-rose-50/70 dark:bg-rose-950/30 text-[10px] text-rose-700 dark:text-rose-300">
                        <strong>[{{ dev.severity }}] {{ dev.criterion }}</strong> ({{ dev.screen }} · {{ dev.viewport }} · {{ dev.theme }}): {{ dev.detail }}
                      </div>
                    }
                  </div>
                }
                @if (parsedScreenshots().length > 0) {
                  <div class="grid grid-cols-2 gap-2 pt-2 max-h-96 overflow-auto">
                    @for (shot of parsedScreenshots(); track shot.caseId) {
                      <div class="border border-zinc-200 dark:border-zinc-800 rounded p-1.5 space-y-1">
                        <div class="flex items-center justify-between font-mono text-[10px]">
                          <span class="truncate" [title]="shot.caseId">{{ shot.caseId }}</span>
                          <fc-status-badge [status]="shot.passed ? 'Passed' : 'Failed'"></fc-status-badge>
                        </div>
                        <a [href]="artifactUrl(vqa.id, shot.fileName)" target="_blank" rel="noopener noreferrer">
                          <img [src]="artifactUrl(vqa.id, shot.fileName)" [alt]="shot.caseId"
                               class="w-full h-24 object-cover object-top rounded border border-zinc-200 dark:border-zinc-700" loading="lazy" />
                        </a>
                        <div class="font-mono text-[10px] text-zinc-500 flex justify-between">
                          <span>Δ{{ shot.maxGeometryDeltaPx }}px</span>
                          <span>console={{ shot.consoleErrorCount }} api={{ shot.apiFailureCount }}</span>
                        </div>
                        @if (shot.error) {
                          <div class="text-[10px] text-rose-600 dark:text-rose-400 break-words">{{ shot.error }}</div>
                        }
                      </div>
                    }
                  </div>
                }
              </div>
            </div>
          }

          <!-- Status Transition / Execution Audit List -->
          <div>
            <div class="font-semibold mb-2 text-zinc-700 dark:text-zinc-300">Status History by Stage ({{ t.executions.length }} runs)</div>
            <div class="rounded-lg border border-zinc-200 dark:border-zinc-800 divide-y divide-zinc-200 dark:divide-zinc-800 overflow-hidden">
              @for (ex of t.executions; track ex.executionId) {
                <div class="p-3 bg-white dark:bg-zinc-900/50 space-y-2">
                  <div class="flex flex-wrap items-center justify-between gap-2">
                    <div class="flex flex-wrap items-center gap-1.5">
                      <fc-status-badge [status]="ex.status"></fc-status-badge>
                      @if (reviewVerdicts[ex.executionId]; as verdict) {
                        <fc-status-badge [status]="verdict"></fc-status-badge>
                      }
                      <span class="font-mono text-[11px] px-1.5 py-0.5 rounded bg-zinc-100 dark:bg-zinc-800 text-zinc-700 dark:text-zinc-300">{{ ex.executionType }}</span>
                      <span class="font-mono text-[11px] text-zinc-500">{{ ex.workerName || 'Unassigned' }} / {{ ex.provider }}</span>
                    </div>
                    <div class="flex items-center gap-2 font-mono text-[11px]">
                      <span class="text-zinc-500">{{ (ex.finishedAt || ex.updatedAt || ex.createdAt) | date:'short' }}</span>
                      @if (t.latestStatus !== 'Merged' && t.latestStatus !== 'Closed' &&
                            (ex.status === 'Failed' || ex.status === 'Recovery Required' || ex.status === 'Cancelled')) {
                        <button type="button" (click)="retryRun.emit(ex)"
                                class="px-2 py-0.5 rounded border border-zinc-200 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">
                          Retry
                        </button>
                      }
                      <button type="button" (click)="toggleLogs(ex.executionId)"
                              class="px-2 py-0.5 rounded border border-zinc-200 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">
                        {{ expandedRunId() === ex.executionId ? 'Hide Logs' : 'Logs' }}
                      </button>
                    </div>
                  </div>
                  @if (ex.errorMessage) {
                    <div class="p-2 rounded border border-rose-200 dark:border-rose-900 bg-rose-50 dark:bg-rose-950/40 text-rose-700 dark:text-rose-300 text-[11px]">
                      {{ ex.errorMessage }}
                    </div>
                  }
                  @if (expandedRunId() === ex.executionId) {
                    <pre class="p-2.5 rounded bg-zinc-950 text-zinc-200 font-mono text-[11px] max-h-64 overflow-auto whitespace-pre-wrap">{{ ex.logs || '(no logs recorded)' }}</pre>
                  }
                </div>
              }
              @if (t.executions.length === 0) {
                <div class="p-3 text-zinc-500 text-center">No execution runs recorded.</div>
              }
            </div>
          </div>

          <!-- PR Lifecycle Audit Events -->
          @if (t.delivery; as pr) {
            <div>
              <div class="font-semibold mb-2 text-zinc-700 dark:text-zinc-300">Lifecycle Audit Events ({{ pr.auditEvents.length }})</div>
              <div class="rounded-lg border border-zinc-200 dark:border-zinc-800 divide-y divide-zinc-100 dark:divide-zinc-800 max-h-80 overflow-auto">
                @for (ev of pr.auditEvents; track ev.id) {
                  <div class="p-2.5 space-y-1 text-[11px]">
                    <div class="flex items-center justify-between gap-2 font-mono">
                      <fc-status-badge [status]="ev.success ? 'Ok' : 'Failed'" [label]="ev.outcome"></fc-status-badge>
                      <span class="text-zinc-400">{{ ev.timestamp | date:'short' }}</span>
                    </div>
                    <div class="text-zinc-700 dark:text-zinc-300 break-words whitespace-pre-wrap">{{ ev.message }}</div>
                  </div>
                }
                @if (pr.auditEvents.length === 0) {
                  <div class="p-3 text-zinc-500 text-center">No audit events recorded yet.</div>
                }
              </div>
            </div>

            @if (pr.latestReviewComment) {
              <div>
                <div class="font-semibold mb-1.5 text-zinc-700 dark:text-zinc-300">Latest AI Review Feedback</div>
                <pre class="p-3 rounded-lg bg-zinc-50 dark:bg-zinc-900 border border-zinc-200 dark:border-zinc-800 whitespace-pre-wrap text-[11px] font-mono max-h-60 overflow-auto">{{ pr.latestReviewComment }}</pre>
              </div>
            }
          }
        </div>
      }
    </fc-detail-drawer>
  `
})
export class TicketAuditDrawerComponent implements OnChanges {
  private readonly api = inject(ApiService);

  @Input() ticket: TicketExecutionGroup | null = null;
  @Input() reviewVerdicts: Record<string, string> = {};
  @Output() close = new EventEmitter<void>();
  @Output() retryRun = new EventEmitter<TaskExecutionDto>();

  readonly expandedRunId = signal<string | null>(null);
  readonly quality = signal<TaskQualityBundleDto | null>(null);
  readonly busy = signal(false);
  readonly actionMsg = signal('');

  ngOnChanges(changes: SimpleChanges) {
    if (changes['ticket']) {
      const next = this.ticket;
      this.actionMsg.set('');
      if (next?.issueKey) {
        void this.loadQuality(next.issueKey);
      } else {
        this.quality.set(null);
      }
    }
  }

  async loadQuality(issueKey: string) {
    try {
      const data = await this.api.getTaskQualityBundle(issueKey);
      this.quality.set(data);
    } catch {
      this.quality.set(null);
    }
  }

  parsedGates(): QualityGateItemDto[] {
    const raw = this.quality()?.latestGateRun?.gatesJson;
    if (!raw) return [];
    try { return JSON.parse(raw) as QualityGateItemDto[]; } catch { return []; }
  }

  parsedScreenshots(): VisualQaScreenshotItemDto[] {
    const raw = this.quality()?.latestVisualQa?.screenshotManifestJson;
    if (!raw) return [];
    try { return JSON.parse(raw) as VisualQaScreenshotItemDto[]; } catch { return []; }
  }

  parsedDeviations(): Array<{ code?: string; severity: string; screen: string; viewport: string; theme: string; criterion: string; detail: string }> {
    const raw = this.quality()?.latestVisualQa?.deviationsJson;
    if (!raw) return [];
    try { return JSON.parse(raw) as Array<{ code?: string; severity: string; screen: string; viewport: string; theme: string; criterion: string; detail: string }>; } catch { return []; }
  }

  artifactUrl(runId: string, fileName: string): string {
    return `/api/v2/quality-gates/artifacts/${encodeURIComponent(runId)}/${encodeURIComponent(fileName)}`;
  }

  async evaluateNow() {
    const key = this.ticket?.issueKey;
    if (!key) return;
    this.busy.set(true);
    try {
      await this.api.evaluateTaskQualityGates(key);
      await this.loadQuality(key);
      this.actionMsg.set('Quality gates re-evaluated.');
    } catch (e: any) {
      this.actionMsg.set(e?.error?.error || 'Failed to evaluate quality gates.');
    } finally {
      this.busy.set(false);
    }
  }

  async runVisualQaNow() {
    const key = this.ticket?.issueKey;
    if (!key) return;
    this.busy.set(true);
    this.actionMsg.set('Running isolated Docker Visual QA...');
    try {
      await this.api.runTaskVisualQa(key);
      await this.api.evaluateTaskQualityGates(key);
      await this.loadQuality(key);
      this.actionMsg.set('Visual QA & gates updated.');
    } catch (e: any) {
      this.actionMsg.set(e?.error?.error || 'Visual QA run failed.');
    } finally {
      this.busy.set(false);
    }
  }

  async reopenTaskNow() {
    const key = this.ticket?.issueKey;
    if (!key) return;
    this.busy.set(true);
    try {
      const res = await this.api.reopenTaskForCorrectiveWork(key, 'Operator reopened task from Quality Gate drawer.');
      await this.loadQuality(key);
      this.actionMsg.set(res?.message || 'Task reopened.');
    } catch (e: any) {
      this.actionMsg.set(e?.error?.error || 'Failed to reopen task.');
    } finally {
      this.busy.set(false);
    }
  }

  toggleLogs(executionId: string) {
    this.expandedRunId.set(this.expandedRunId() === executionId ? null : executionId);
  }

  onClose() {
    this.expandedRunId.set(null);
    this.close.emit();
  }
}
