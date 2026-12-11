import { Component, OnInit, inject, signal } from '@angular/core';
import { DatePipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ApiService } from '../../core/api.service';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

@Component({
  selector: 'fc-req-overview',
  standalone: true,
  imports: [FormsModule, DatePipe, StatusBadgeComponent],
  template: `
    <div class="space-y-5">
      <div class="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 class="text-lg font-semibold">Requirement Synchronization Overview</h1>
          <p class="text-xs text-zinc-500">Deterministic Contract V2 GitHub ingestion and Jira provisioning with strict manual review gate.</p>
        </div>
        <div class="flex flex-wrap gap-2">
          <button type="button" (click)="runSync(true)" [disabled]="busy()" class="px-3 py-1.5 text-xs rounded border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">Validate Only (Dry Run)</button>
          <button type="button" (click)="runSync(false)" [disabled]="busy()" class="px-3 py-1.5 text-xs font-medium rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900">Sync Now</button>
          <button type="button" (click)="retry()" [disabled]="busy()" class="px-3 py-1.5 text-xs rounded border border-zinc-300 dark:border-zinc-700">Retry Failures</button>
          @if (overview()?.source?.isEnabled) {
            <button type="button" (click)="toggleSync(false)" class="px-3 py-1.5 text-xs rounded border border-amber-300 text-amber-700">Pause Sync</button>
          } @else {
            <button type="button" (click)="toggleSync(true)" class="px-3 py-1.5 text-xs rounded border border-emerald-300 text-emerald-700">Resume Sync</button>
          }
        </div>
      </div>

      @if (syncReport(); as r) {
        <div class="p-3.5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900 text-xs space-y-1">
          <div class="font-semibold">{{ r.validateOnly ? 'Dry-Run Validation Result' : 'Sync Execution Result' }} ({{ r.success ? 'Success' : 'Failed' }})</div>
          <div class="font-mono text-[11px] text-zinc-500">Files scanned: {{ r.filesScanned }} · Discovered: {{ r.discoveredCount }} · Validated: {{ r.validatedCount }} · Provisioned: {{ r.provisionedCount }} · Rejected/Blocked: {{ r.rejectedOrBlockedCount }}</div>
          @for (m of r.messages; track $index) {
            <div class="font-mono text-[11px] text-zinc-700 dark:text-zinc-300">• {{ m }}</div>
          }
        </div>
      }

      @if (overview(); as o) {
        <div class="grid grid-cols-1 md:grid-cols-4 gap-3">
          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
            <div class="text-[11px] uppercase text-zinc-500">Pending Requirements</div>
            <div class="text-2xl font-mono font-semibold mt-1">{{ o.pendingCount }}</div>
          </div>
          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
            <div class="text-[11px] uppercase text-zinc-500">Completed</div>
            <div class="text-2xl font-mono font-semibold mt-1 text-emerald-600">{{ o.completedCount }}</div>
          </div>
          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
            <div class="text-[11px] uppercase text-zinc-500">Failed / Blocked</div>
            <div class="text-2xl font-mono font-semibold mt-1 text-rose-600">{{ o.failedOrBlockedCount }}</div>
          </div>
          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
            <div class="text-[11px] uppercase text-zinc-500">Created Jira Tickets</div>
            <div class="text-2xl font-mono font-semibold mt-1">{{ o.createdJiraTicketsCount }}</div>
          </div>
        </div>

        <div class="grid grid-cols-1 lg:grid-cols-2 gap-4">
          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-2.5 text-xs">
            <div class="flex items-center justify-between">
              <h2 class="font-semibold uppercase tracking-wider text-zinc-500 text-[11px]">Connection & Sync Telemetry</h2>
              <button type="button" (click)="load(true)" class="text-[11px] underline text-zinc-500">Test Jira</button>
            </div>
            <div class="flex justify-between"><span class="text-zinc-500">Polling Status</span><fc-status-badge [status]="o.source.isEnabled ? 'Running' : 'Paused'" [label]="o.source.isEnabled ? 'Enabled' : 'Paused'"></fc-status-badge></div>
            <div class="flex justify-between"><span class="text-zinc-500">Jira Integration</span><fc-status-badge [status]="o.jiraConfigured ? (o.jiraConnected ? 'Connected' : 'Ready') : 'Warning'" [label]="o.jiraConnectionDetail"></fc-status-badge></div>
            <div class="flex justify-between"><span class="text-zinc-500">Last Successful Sync</span><span class="font-mono">{{ o.source.lastSuccessfulSyncAtUtc ? (o.source.lastSuccessfulSyncAtUtc | date:'medium') : 'Never' }}</span></div>
            <div class="flex justify-between"><span class="text-zinc-500">Next Scheduled Poll</span><span class="font-mono">{{ o.source.nextScheduledSyncAtUtc ? (o.source.nextScheduledSyncAtUtc | date:'medium') : '-' }}</span></div>
          </div>

          <form (ngSubmit)="saveSource()" class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-3 text-xs">
            <div class="font-semibold uppercase tracking-wider text-zinc-500 text-[11px]">Trusted GitHub Publication Policy</div>
            <div class="grid grid-cols-3 gap-2">
              <div>
                <label class="block text-[11px] text-zinc-500 mb-1">Owner</label>
                <input name="ro" [(ngModel)]="srcForm.repoOwner" class="w-full px-2.5 py-1 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" />
              </div>
              <div>
                <label class="block text-[11px] text-zinc-500 mb-1">Repository</label>
                <input name="rn" [(ngModel)]="srcForm.repoName" class="w-full px-2.5 py-1 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" />
              </div>
              <div>
                <label class="block text-[11px] text-zinc-500 mb-1">Branch</label>
                <input name="br" [(ngModel)]="srcForm.branch" class="w-full px-2.5 py-1 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" />
              </div>
            </div>
            <div class="grid grid-cols-2 gap-2">
              <div>
                <label class="block text-[11px] text-zinc-500 mb-1">Authorized Publishers (CSV)</label>
                <input name="pub" [(ngModel)]="publishersCsv" class="w-full px-2.5 py-1 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" />
              </div>
              <div>
                <label class="block text-[11px] text-zinc-500 mb-1">Poll Interval (sec)</label>
                <input name="poll" type="number" [(ngModel)]="srcForm.pollingIntervalSeconds" class="w-full px-2.5 py-1 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" />
              </div>
            </div>
            <div class="flex items-center justify-between pt-1">
              <label class="flex items-center gap-2"><input type="checkbox" name="sig" [(ngModel)]="srcForm.requireCommitSignature" /> Require Verified GitHub Commit Signature</label>
              <button type="submit" class="px-3 py-1.5 rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900">Save Policy</button>
            </div>
          </form>
        </div>
      }
    </div>
  `
})
export class ReqOverviewComponent implements OnInit {
  private readonly api = inject(ApiService);
  readonly overview = signal<any>(null);
  readonly syncReport = signal<any>(null);
  readonly busy = signal(false);
  srcForm: any = {};
  publishersCsv = '';

  ngOnInit() { this.load(false); }

  async load(testConnections: boolean) {
    const o = await this.api.getRequirementOverview(testConnections);
    this.overview.set(o);
    this.srcForm = { ...o.source };
    try { this.publishersCsv = (JSON.parse(o.source.authorizedPublishersJson || '[]') as string[]).join(', '); } catch { this.publishersCsv = ''; }
  }

  async saveSource() {
    const publishers = this.publishersCsv.split(',').map(s => s.trim()).filter(Boolean);
    await this.api.updateRequirementSource({
      repoOwner: this.srcForm.repoOwner,
      repoName: this.srcForm.repoName,
      branch: this.srcForm.branch,
      approvedPathPrefix: this.srcForm.approvedPathPrefix || 'requirements/approved',
      authorizedPublishers: publishers,
      requireCommitSignature: Boolean(this.srcForm.requireCommitSignature),
      pollingIntervalSeconds: Number(this.srcForm.pollingIntervalSeconds) || 120,
      isEnabled: Boolean(this.srcForm.isEnabled),
      credentialId: this.srcForm.credentialId || null
    });
    await this.load(false);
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
}
