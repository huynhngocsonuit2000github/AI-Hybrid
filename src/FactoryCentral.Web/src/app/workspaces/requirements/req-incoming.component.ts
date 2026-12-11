import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ApiService } from '../../core/api.service';
import { IncomingRequirementDto } from '../../core/models';
import { DetailDrawerComponent } from '../../shared/detail-drawer.component';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

@Component({
  selector: 'fc-req-incoming',
  standalone: true,
  imports: [FormsModule, DetailDrawerComponent, StatusBadgeComponent],
  template: `
    <div class="space-y-4">
      <div class="flex items-center justify-between">
        <div>
          <h1 class="text-lg font-semibold">Incoming Requirements</h1>
          <p class="text-xs text-zinc-500">Read-only monitor of approved requirements discovered from GitHub. Approval occurs externally before publication.</p>
        </div>
        <button type="button" (click)="load()" class="px-3 py-1.5 text-xs rounded border border-zinc-200 dark:border-zinc-800">Refresh</button>
      </div>

      <input [ngModel]="search()" (ngModelChange)="search.set($event)" placeholder="Search by requirement ID, project, or title..."
             class="w-72 px-3 py-1.5 text-xs rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900" />

      <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
        <table class="w-full text-left border-collapse text-xs">
          <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-[11px]">
            <tr>
              <th class="px-4 py-2.5 font-medium">Requirement ID / Title</th>
              <th class="px-4 py-2.5 font-medium">Project / Rev</th>
              <th class="px-4 py-2.5 font-medium">Provenance</th>
              <th class="px-4 py-2.5 font-medium">Validation</th>
              <th class="px-4 py-2.5 font-medium">Processing</th>
              <th class="px-4 py-2.5 font-medium">Tasks</th>
            </tr>
          </thead>
          <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
            @for (r of filtered(); track r.id) {
              <tr class="hover:bg-zinc-50 dark:hover:bg-zinc-900/80 cursor-pointer" (click)="openDetail(r)">
                <td class="px-4 py-2.5">
                  <div class="font-medium">{{ r.title }}</div>
                  <div class="text-[11px] font-mono text-zinc-500">{{ r.requirementId }} · v{{ r.version }}</div>
                </td>
                <td class="px-4 py-2.5 font-mono text-[11px]">{{ r.projectId }} · {{ r.sourceCommit.slice(0, 8) }}</td>
                <td class="px-4 py-2.5">
                  <fc-status-badge [status]="r.provenanceVerified ? 'Ok' : 'Rejected'" [label]="r.publisherIdentity || 'Unverified'"></fc-status-badge>
                </td>
                <td class="px-4 py-2.5"><fc-status-badge [status]="r.validationStatus"></fc-status-badge></td>
                <td class="px-4 py-2.5"><fc-status-badge [status]="r.processingState"></fc-status-badge></td>
                <td class="px-4 py-2.5 font-mono">{{ r.taskCount }}</td>
              </tr>
            } @empty {
              <tr><td colspan="6" class="px-4 py-6 text-center text-zinc-500">No incoming requirements recorded yet.</td></tr>
            }
          </tbody>
        </table>
      </div>

      <fc-detail-drawer [open]="!!detail()" [title]="detail()?.requirement?.requirementId || ''" subtitle="Requirement Inspection" (close)="detail.set(null)">
        @if (detail(); as d) {
          <div class="space-y-4 text-xs">
            <div class="p-3 rounded border border-zinc-200 dark:border-zinc-800 space-y-1 font-mono text-[11px]">
              <div><span class="text-zinc-500">Payload SHA-256:</span> {{ d.requirement.payloadHash }}</div>
              <div><span class="text-zinc-500">Provenance:</span> {{ d.requirement.provenanceDetail }}</div>
              <div><a [href]="d.requirement.gitHubBlobUrl" target="_blank" rel="noopener noreferrer" class="underline text-sky-600 dark:text-sky-400">Open on GitHub ↗</a></div>
            </div>
            @if (d.requirement.lastError) {
              <div class="p-3 rounded border border-rose-200 dark:border-rose-900 bg-rose-50 dark:bg-rose-950/40 text-rose-700 dark:text-rose-300">
                {{ d.requirement.lastError }}
              </div>
            }
            @if (d.jiraTickets?.length > 0) {
              <div class="space-y-1.5">
                <div class="font-semibold">Created Jira Tickets (Manual Review Gate Active)</div>
                @for (t of d.jiraTickets; track t.id) {
                  <div class="px-3 py-1.5 rounded border border-zinc-200 dark:border-zinc-800 flex justify-between font-mono text-[11px]">
                    <span>{{ t.taskId }} → <a [href]="t.jiraBrowseUrl" target="_blank" rel="noopener noreferrer" class="underline text-sky-600 dark:text-sky-400">{{ t.jiraIssueKey }}</a></span>
                    <span class="text-zinc-500">{{ t.issueType }} · {{ t.initialStatus }}</span>
                  </div>
                }
              </div>
            }
            <div>
              <div class="font-semibold mb-1">Approved Payload JSON</div>
              <pre class="p-3 rounded bg-zinc-950 text-zinc-200 font-mono text-[11px] max-h-72 overflow-auto">{{ d.requirement.payloadJson }}</pre>
            </div>
          </div>
        }
      </fc-detail-drawer>
    </div>
  `
})
export class ReqIncomingComponent implements OnInit {
  private readonly api = inject(ApiService);
  readonly items = signal<IncomingRequirementDto[]>([]);
  readonly detail = signal<any>(null);
  readonly search = signal('');

  readonly filtered = computed(() => {
    const q = this.search().toLowerCase();
    return this.items().filter(i => !q ||
      i.requirementId.toLowerCase().includes(q) ||
      i.projectId.toLowerCase().includes(q) ||
      i.title.toLowerCase().includes(q));
  });

  ngOnInit() { this.load(); }
  async load() { this.items.set(await this.api.listIncomingRequirements()); }
  async openDetail(r: IncomingRequirementDto) { this.detail.set(await this.api.getIncomingRequirementDetail(r.id)); }
}
