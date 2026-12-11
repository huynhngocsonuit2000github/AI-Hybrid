import { Component, OnInit, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ApiService } from '../../core/api.service';
import { AiAccountDto, PoolWorkerView } from '../../core/models';
import { DetailDrawerComponent } from '../../shared/detail-drawer.component';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

@Component({
  selector: 'fc-ai-accounts',
  standalone: true,
  imports: [FormsModule, DetailDrawerComponent, StatusBadgeComponent],
  template: `
    <div class="space-y-4">
      <div class="flex items-center justify-between">
        <div>
          <h1 class="text-lg font-semibold">AI Accounts</h1>
          <p class="text-xs text-zinc-500">Configure Codex & Antigravity CLI accounts, concurrency limits, worker associations, and cooldown policies. Credentials remain isolated inside worker auth volumes.</p>
        </div>
        <button type="button" (click)="openNew()" class="px-3 py-1.5 text-xs font-medium rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900">
          + Add Account
        </button>
      </div>

      @if (msg()) {
        <div class="px-3 py-2 rounded text-xs border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900">{{ msg() }}</div>
      }

      <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
        <table class="w-full text-left border-collapse text-xs">
          <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-[11px]">
            <tr>
              <th class="px-4 py-2.5 font-medium">Account</th>
              <th class="px-4 py-2.5 font-medium">Provider / Model</th>
              <th class="px-4 py-2.5 font-medium">Auth & Availability</th>
              <th class="px-4 py-2.5 font-medium">Workers</th>
              <th class="px-4 py-2.5 font-medium">Concurrency</th>
              <th class="px-4 py-2.5 font-medium text-right">Actions</th>
            </tr>
          </thead>
          <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
            @for (a of accounts(); track a.id) {
              <tr>
                <td class="px-4 py-2.5">
                  <div class="font-medium">{{ a.displayName }}</div>
                  <div class="text-[11px] font-mono text-zinc-500">{{ a.accountEmail || 'unlinked email' }} · {{ a.subscriptionType || 'standard' }}</div>
                </td>
                <td class="px-4 py-2.5 font-mono text-[11px]">{{ a.provider }} / {{ a.defaultModel || 'default' }}</td>
                <td class="px-4 py-2.5 space-x-1">
                  <fc-status-badge [status]="a.authStatus"></fc-status-badge>
                  @if (a.cooldownUntilUtc) {
                    <fc-status-badge status="Cooldown"></fc-status-badge>
                  }
                </td>
                <td class="px-4 py-2.5 font-mono text-[11px]">{{ a.linkedWorkers.length }} linked</td>
                <td class="px-4 py-2.5 font-mono">{{ a.activeExecutions }} / {{ a.maxConcurrentExecutions }}</td>
                <td class="px-4 py-2.5 text-right space-x-1.5 whitespace-nowrap">
                  <button type="button" (click)="verify(a)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700">Verify</button>
                  @if (a.cooldownUntilUtc) {
                    <button type="button" (click)="clearCooldown(a)" class="px-2 py-1 rounded border border-amber-300 text-amber-700">Clear Cooldown</button>
                  }
                  <button type="button" (click)="edit(a)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700">Edit</button>
                </td>
              </tr>
            } @empty {
              <tr><td colspan="6" class="px-4 py-6 text-center text-zinc-500">No AI accounts configured yet.</td></tr>
            }
          </tbody>
        </table>
      </div>

      <fc-detail-drawer [open]="drawerOpen()" [title]="editingId ? 'Edit AI Account' : 'Create AI Account'" subtitle="Provider Account Metadata" (close)="drawerOpen.set(false)">
        <form (ngSubmit)="save()" class="space-y-3 text-xs">
          <div>
            <label class="block font-medium mb-1">Display Name</label>
            <input name="dn" [(ngModel)]="form.displayName" required class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
          </div>
          <div class="grid grid-cols-2 gap-3">
            <div>
              <label class="block font-medium mb-1">Provider</label>
              <select name="p" [(ngModel)]="form.provider" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-900">
                <option value="codex">codex</option>
                <option value="agy">agy</option>
              </select>
            </div>
            <div>
              <label class="block font-medium mb-1">Subscription Type</label>
              <input name="sub" [(ngModel)]="form.subscriptionType" placeholder="plus / pro / team" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
            </div>
          </div>
          <div class="grid grid-cols-2 gap-3">
            <div>
              <label class="block font-medium mb-1">Default Model</label>
              <input name="dm" [(ngModel)]="form.defaultModel" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" />
            </div>
            <div>
              <label class="block font-medium mb-1">Max Concurrency</label>
              <input name="mc" type="number" min="1" max="16" [(ngModel)]="form.maxConcurrentExecutions" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
            </div>
          </div>
          @if (editingId && poolWorkers().length > 0) {
            <div class="pt-2 border-t border-zinc-200 dark:border-zinc-800">
              <div class="font-medium mb-1">Link Primary Worker</div>
              <div class="flex gap-2">
                <select name="lw" [(ngModel)]="linkWorkerId" class="flex-1 px-2 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-900">
                  @for (pw of poolWorkers(); track pw.worker.workerId) {
                    <option [value]="pw.worker.workerId">{{ pw.worker.displayName }}</option>
                  }
                </select>
                <button type="button" (click)="linkWorker()" class="px-2.5 py-1 rounded border border-zinc-300 dark:border-zinc-700">Link</button>
              </div>
            </div>
          }
          <div class="pt-3 flex justify-end gap-2">
            <button type="button" (click)="drawerOpen.set(false)" class="px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700">Cancel</button>
            <button type="submit" class="px-3 py-1.5 rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900">Save</button>
          </div>
        </form>
      </fc-detail-drawer>
    </div>
  `
})
export class AiAccountsComponent implements OnInit {
  private readonly api = inject(ApiService);
  readonly accounts = signal<AiAccountDto[]>([]);
  readonly poolWorkers = signal<PoolWorkerView[]>([]);
  readonly drawerOpen = signal(false);
  readonly msg = signal('');
  editingId: string | null = null;
  linkWorkerId = '';
  form: any = { displayName: '', provider: 'codex', subscriptionType: '', defaultModel: '', maxConcurrentExecutions: 1, isEnabled: true };

  ngOnInit() { this.load(); }

  async load() {
    const [a, p] = await Promise.all([this.api.listAiAccounts(), this.api.listPool()]);
    this.accounts.set(a);
    this.poolWorkers.set(p);
    if (!this.linkWorkerId && p.length > 0) this.linkWorkerId = p[0].worker.workerId;
  }

  openNew() {
    this.editingId = null;
    this.form = { displayName: '', provider: 'codex', subscriptionType: '', defaultModel: '', maxConcurrentExecutions: 1, isEnabled: true };
    this.drawerOpen.set(true);
  }

  edit(a: AiAccountDto) {
    this.editingId = a.id;
    this.form = { displayName: a.displayName, provider: a.provider, subscriptionType: a.subscriptionType || '', defaultModel: a.defaultModel || '', maxConcurrentExecutions: a.maxConcurrentExecutions, isEnabled: a.isEnabled };
    this.drawerOpen.set(true);
  }

  async save() {
    if (this.editingId) await this.api.updateAiAccount(this.editingId, this.form);
    else await this.api.createAiAccount(this.form);
    this.drawerOpen.set(false);
    this.msg.set('Saved AI account.');
    await this.load();
  }

  async linkWorker() {
    if (!this.editingId || !this.linkWorkerId) return;
    await this.api.linkAccountWorker(this.editingId, this.linkWorkerId, true);
    this.msg.set('Linked worker to AI account.');
    await this.load();
  }

  async verify(a: AiAccountDto) {
    try {
      await this.api.verifyAiAccount(a.id);
      this.msg.set(`Verified ${a.displayName}.`);
      await this.load();
    } catch (e: any) {
      this.msg.set(e?.error?.error || 'Verification requires a linked online worker.');
    }
  }

  async clearCooldown(a: AiAccountDto) {
    await this.api.clearAccountCooldown(a.id);
    this.msg.set(`Cleared cooldown on ${a.displayName}.`);
    await this.load();
  }
}
