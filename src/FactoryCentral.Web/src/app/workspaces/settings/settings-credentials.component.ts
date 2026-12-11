import { Component, OnInit, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ApiService } from '../../core/api.service';
import { DetailDrawerComponent } from '../../shared/detail-drawer.component';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

@Component({
  selector: 'fc-settings-credentials',
  standalone: true,
  imports: [FormsModule, DetailDrawerComponent, StatusBadgeComponent],
  template: `
    <div class="space-y-4">
      <div class="flex items-center justify-between">
        <div>
          <h1 class="text-lg font-semibold">Credentials</h1>
          <p class="text-xs text-zinc-500">Encrypted GitHub Personal Access Tokens for private repos & PR automation. Tokens are encrypted with AES-GCM and never echoed.</p>
        </div>
        <button type="button" (click)="drawerOpen.set(true)" class="px-3 py-1.5 text-xs font-medium rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900">+ Add Credential</button>
      </div>

      @if (msg()) {
        <div class="px-3 py-2 rounded text-xs border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900">{{ msg() }}</div>
      }

      <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
        <table class="w-full text-left border-collapse text-xs">
          <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-[11px]">
            <tr>
              <th class="px-4 py-2.5 font-medium">Name</th>
              <th class="px-4 py-2.5 font-medium">GitHub Username</th>
              <th class="px-4 py-2.5 font-medium">Status</th>
              <th class="px-4 py-2.5 font-medium">Detail</th>
              <th class="px-4 py-2.5 font-medium text-right">Actions</th>
            </tr>
          </thead>
          <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
            @for (c of credentials(); track c.id) {
              <tr>
                <td class="px-4 py-2.5 font-medium">{{ c.name }}</td>
                <td class="px-4 py-2.5 font-mono text-[11px]">{{ c.username }}</td>
                <td class="px-4 py-2.5"><fc-status-badge [status]="c.authStatus"></fc-status-badge></td>
                <td class="px-4 py-2.5 text-[11px] text-zinc-500">{{ c.detail || '-' }}</td>
                <td class="px-4 py-2.5 text-right space-x-1.5">
                  <button type="button" (click)="test(c.id)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700">Test</button>
                  <button type="button" (click)="remove(c.id)" class="px-2 py-1 rounded border border-rose-200 dark:border-rose-900 text-rose-600 dark:text-rose-400">Delete</button>
                </td>
              </tr>
            } @empty {
              <tr><td colspan="5" class="px-4 py-6 text-center text-zinc-500">No credentials stored yet.</td></tr>
            }
          </tbody>
        </table>
      </div>

      <fc-detail-drawer [open]="drawerOpen()" title="Add GitHub Credential" subtitle="Server-Side Encrypted PAT" (close)="drawerOpen.set(false)">
        <form (ngSubmit)="create()" class="space-y-3 text-xs">
          <div>
            <label class="block font-medium mb-1">Credential Name</label>
            <input name="n" [(ngModel)]="form.name" required class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
          </div>
          <div>
            <label class="block font-medium mb-1">GitHub Username</label>
            <input name="u" [(ngModel)]="form.username" required class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" />
          </div>
          <div>
            <label class="block font-medium mb-1">Personal Access Token</label>
            <input name="t" type="password" [(ngModel)]="form.token" required class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" />
          </div>
          <div class="pt-3 flex justify-end gap-2">
            <button type="button" (click)="drawerOpen.set(false)" class="px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700">Cancel</button>
            <button type="submit" class="px-3 py-1.5 rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900">Encrypt & Save</button>
          </div>
        </form>
      </fc-detail-drawer>
    </div>
  `
})
export class SettingsCredentialsComponent implements OnInit {
  private readonly api = inject(ApiService);
  readonly credentials = signal<any[]>([]);
  readonly drawerOpen = signal(false);
  readonly msg = signal('');
  form = { name: '', username: '', token: '' };

  ngOnInit() { this.load(); }
  async load() { this.credentials.set(await this.api.listCredentials()); }

  async create() {
    await this.api.createCredential(this.form);
    this.form = { name: '', username: '', token: '' };
    this.drawerOpen.set(false);
    this.msg.set('Credential encrypted and saved.');
    await this.load();
  }

  async test(id: string) {
    const res = await this.api.testCredential(id);
    this.msg.set(res.detail);
    await this.load();
  }

  async remove(id: string) {
    await this.api.deleteCredential(id);
    await this.load();
  }
}
