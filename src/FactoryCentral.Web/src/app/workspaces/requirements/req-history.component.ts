import { Component, OnInit, inject, signal } from '@angular/core';
import { DatePipe } from '@angular/common';
import { ApiService } from '../../core/api.service';
import { SyncEventDto } from '../../core/models';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

@Component({
  selector: 'fc-req-history',
  standalone: true,
  imports: [DatePipe, StatusBadgeComponent],
  template: `
    <div class="space-y-4">
      <div class="flex items-center justify-between">
        <div>
          <h1 class="text-lg font-semibold">Processing History & Receipts</h1>
          <p class="text-xs text-zinc-500">Local operational audit receipts for validation, Jira provisioning, dependency links, and retries.</p>
        </div>
        <button type="button" (click)="load()" class="px-3 py-1.5 text-xs rounded border border-zinc-200 dark:border-zinc-800">Refresh</button>
      </div>

      <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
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
              <tr><td colspan="5" class="px-4 py-6 text-center text-zinc-500">No synchronization events logged yet.</td></tr>
            }
          </tbody>
        </table>
      </div>
    </div>
  `
})
export class ReqHistoryComponent implements OnInit {
  private readonly api = inject(ApiService);
  readonly events = signal<SyncEventDto[]>([]);

  ngOnInit() { this.load(); }
  async load() { this.events.set(await this.api.listRequirementEvents()); }
}
