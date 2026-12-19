import { Component, OnDestroy, OnInit, inject, signal } from '@angular/core';
import { DatePipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { Subscription } from 'rxjs';
import { ApiService } from '../../core/api.service';
import { SyncEventDto } from '../../core/models';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

@Component({
  selector: 'fc-req-history',
  standalone: true,
  imports: [DatePipe, FormsModule, StatusBadgeComponent],
  template: `
    <div class="space-y-4">
      <div class="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 class="text-lg font-semibold">Processing History & Receipts</h1>
          <p class="text-xs text-zinc-500">Local operational audit receipts for validation, Jira provisioning, dependency links, and retries.</p>
        </div>
        <div class="flex items-center gap-2">
          <select [ngModel]="selectedProjectId()" (ngModelChange)="selectProject($event)"
                  class="px-2.5 py-1.5 text-xs rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900">
            <option value="">All Projects</option>
            @for (pid of projectIds(); track pid) {
              <option [value]="pid">{{ pid }}</option>
            }
          </select>
          <button type="button" (click)="load()" class="px-3 py-1.5 text-xs rounded border border-zinc-200 dark:border-zinc-800">Refresh</button>
        </div>
      </div>

      <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-x-auto bg-white dark:bg-zinc-900/60">
        <table class="w-full text-left border-collapse text-xs">
          <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-[11px]">
            <tr>
              <th class="px-4 py-2.5 font-medium">Timestamp</th>
              <th class="px-4 py-2.5 font-medium">Requirement</th>
              <th class="px-4 py-2.5 font-medium">Event / State</th>
              <th class="px-4 py-2.5 font-medium">Receipt</th>
              <th class="px-4 py-2.5 font-medium">Message</th>
            </tr>
          </thead>
          <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
            @for (ev of events(); track ev.id) {
              <tr>
                <td class="px-4 py-2 font-mono text-[11px] text-zinc-500 whitespace-nowrap">{{ ev.createdAtUtc | date:'short' }}</td>
                <td class="px-4 py-2 font-mono text-[11px]">{{ ev.requirementId }} v{{ ev.requirementVersion }}</td>
                <td class="px-4 py-2 space-x-1 whitespace-nowrap">
                  <span class="font-mono text-[11px]">{{ ev.eventType }}</span>
                  <fc-status-badge [status]="ev.state === 'Succeeded' ? 'Completed' : ev.state"></fc-status-badge>
                </td>
                <td class="px-4 py-2 font-mono text-[11px]">{{ ev.receiptJson || '-' }}</td>
                <td class="px-4 py-2 text-zinc-700 dark:text-zinc-300">{{ ev.message }}</td>
              </tr>
            } @empty {
              <tr><td colspan="5" class="px-4 py-6 text-center text-zinc-500">No synchronization events logged for the selected scope.</td></tr>
            }
          </tbody>
        </table>
      </div>
    </div>
  `
})
export class ReqHistoryComponent implements OnInit, OnDestroy {
  private readonly api = inject(ApiService);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private qSub?: Subscription;

  readonly events = signal<SyncEventDto[]>([]);
  readonly selectedProjectId = signal('');
  readonly projectIds = signal<string[]>([]);

  ngOnInit() {
    this.qSub = this.route.queryParamMap.subscribe(q => {
      const pid = (q.get('projectId') || '').trim().toLowerCase();
      this.selectedProjectId.set(pid);
      this.load();
    });
  }

  ngOnDestroy() { this.qSub?.unsubscribe(); }

  selectProject(pid: string) {
    this.router.navigate([], {
      relativeTo: this.route,
      queryParams: { projectId: pid || null },
      queryParamsHandling: 'merge',
      replaceUrl: true
    });
  }

  async load() {
    const pid = this.selectedProjectId() || null;
    const [evs, projects, maps] = await Promise.all([
      this.api.listRequirementEvents(150, pid),
      this.api.listProjects().catch(() => []),
      this.api.listJiraMappings().catch(() => [])
    ]);
    this.events.set(evs);
    const ids = new Set<string>();
    for (const p of projects) ids.add((p.project.knowledgeProjectId || p.project.name).toLowerCase());
    for (const m of maps) ids.add(m.projectId.toLowerCase());
    if (pid) ids.add(pid);
    this.projectIds.set(Array.from(ids).sort());
  }
}
