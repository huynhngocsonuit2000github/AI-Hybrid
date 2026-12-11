import { Component, OnInit, inject, signal } from '@angular/core';
import { DatePipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ApiService } from '../../core/api.service';

@Component({
  selector: 'fc-settings-logs',
  standalone: true,
  imports: [FormsModule, DatePipe],
  template: `
    <div class="space-y-4">
      <div class="flex items-center justify-between">
        <div>
          <h1 class="text-lg font-semibold">System Logs</h1>
          <p class="text-xs text-zinc-500">Combined orchestration audit trail and container lifecycle activity.</p>
        </div>
        <button type="button" (click)="load()" class="px-3 py-1.5 text-xs rounded border border-zinc-200 dark:border-zinc-800">Refresh</button>
      </div>

      <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
        <table class="w-full text-left border-collapse text-xs">
          <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-[11px]">
            <tr>
              <th class="px-4 py-2.5 font-medium">Timestamp</th>
              <th class="px-4 py-2.5 font-medium">Outcome / Kind</th>
              <th class="px-4 py-2.5 font-medium">Message</th>
            </tr>
          </thead>
          <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
            @for (row of logs(); track $index) {
              <tr>
                <td class="px-4 py-2 font-mono text-[11px] text-zinc-500 whitespace-nowrap">{{ row.ts | date:'medium' }}</td>
                <td class="px-4 py-2 font-mono text-[11px]">{{ row.kind }}</td>
                <td class="px-4 py-2 text-zinc-800 dark:text-zinc-200">{{ row.message }}</td>
              </tr>
            } @empty {
              <tr><td colspan="3" class="px-4 py-6 text-center text-zinc-500">No logs recorded yet.</td></tr>
            }
          </tbody>
        </table>
      </div>
    </div>
  `
})
export class SettingsLogsComponent implements OnInit {
  private readonly api = inject(ApiService);
  readonly logs = signal<{ ts: any; kind: string; message: string }[]>([]);

  ngOnInit() { this.load(); }

  async load() {
    const res = await this.api.getSystemLogs(150);
    const merged = [
      ...(res.activity || []).map((a: any) => ({ ts: a.timestampUtc, kind: a.kind, message: a.message })),
      ...(res.intake || []).map((i: any) => ({ ts: i.timestamp, kind: i.outcome, message: i.message }))
    ];
    this.logs.set(merged);
  }
}
