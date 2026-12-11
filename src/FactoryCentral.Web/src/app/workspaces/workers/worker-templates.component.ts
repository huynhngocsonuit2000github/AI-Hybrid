import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ApiService } from '../../core/api.service';
import { TemplateWrapperDto, WorkerTemplateDto } from '../../core/models';
import { DetailDrawerComponent } from '../../shared/detail-drawer.component';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

@Component({
  selector: 'fc-worker-templates',
  standalone: true,
  imports: [FormsModule, DetailDrawerComponent, StatusBadgeComponent],
  template: `
    <div class="space-y-4">
      <div class="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 class="text-lg font-semibold">Worker Templates</h1>
          <p class="text-xs text-zinc-500">Versioned container blueprints. Edits never silently mutate running workers.</p>
        </div>
        <button type="button" (click)="openNew()"
                class="px-3 py-1.5 text-xs font-medium rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900">
          + New Template
        </button>
      </div>

      <div class="flex items-center gap-3">
        <input [ngModel]="search()" (ngModelChange)="search.set($event)" placeholder="Search templates..."
               class="w-64 px-3 py-1.5 text-xs rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900" />
        <label class="flex items-center gap-1.5 text-xs text-zinc-600 dark:text-zinc-400">
          <input type="checkbox" [ngModel]="showArchived()" (ngModelChange)="showArchived.set($event)" /> Show archived
        </label>
      </div>

      @if (message()) {
        <div class="px-3 py-2 rounded text-xs border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900">{{ message() }}</div>
      }
      @if (error()) {
        <div class="px-3 py-2 rounded text-xs border border-rose-200 dark:border-rose-900 bg-rose-50 dark:bg-rose-950/40 text-rose-700 dark:text-rose-300">{{ error() }}</div>
      }

      <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
        <table class="w-full text-left border-collapse text-xs">
          <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-[11px]">
            <tr>
              <th class="px-4 py-2.5 font-medium">Name</th>
              <th class="px-4 py-2.5 font-medium">Provider</th>
              <th class="px-4 py-2.5 font-medium">Image</th>
              <th class="px-4 py-2.5 font-medium">Resources</th>
              <th class="px-4 py-2.5 font-medium">Version</th>
              <th class="px-4 py-2.5 font-medium">Status</th>
              <th class="px-4 py-2.5 font-medium text-right">Actions</th>
            </tr>
          </thead>
          <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
            @for (item of filtered(); track item.template.id) {
              <tr>
                <td class="px-4 py-2.5">
                  <div class="font-medium text-zinc-900 dark:text-zinc-100">{{ item.template.name }}</div>
                  <div class="text-[11px] text-zinc-500 truncate max-w-xs">{{ item.template.description }}</div>
                </td>
                <td class="px-4 py-2.5 font-mono">{{ item.template.provider }}</td>
                <td class="px-4 py-2.5 font-mono text-[11px]">{{ item.template.resolvedImage }}</td>
                <td class="px-4 py-2.5 font-mono text-[11px]">{{ item.template.cpuLimit }} CPU / {{ item.template.memoryMiB }} MiB</td>
                <td class="px-4 py-2.5 font-mono">v{{ item.template.version }}</td>
                <td class="px-4 py-2.5">
                  <fc-status-badge [status]="item.isArchived ? 'Paused' : (item.template.baseImageAvailable ? 'Ready' : 'Warning')"
                                   [label]="item.isArchived ? 'Archived' : (item.template.baseImageAvailable ? 'Active' : 'Image Missing')"></fc-status-badge>
                </td>
                <td class="px-4 py-2.5 text-right space-x-1.5 whitespace-nowrap">
                  <button type="button" (click)="openEdit(item.template)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">Edit</button>
                  <button type="button" (click)="clone(item.template)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">Clone</button>
                  <button type="button" (click)="validate(item.template)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">Validate</button>
                  <button type="button" (click)="toggleArchive(item)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">
                    {{ item.isArchived ? 'Unarchive' : 'Archive' }}
                  </button>
                </td>
              </tr>
            } @empty {
              <tr><td colspan="7" class="px-4 py-6 text-center text-zinc-500">{{ loading() ? 'Loading templates...' : 'No templates matched your filter.' }}</td></tr>
            }
          </tbody>
        </table>
      </div>

      <fc-detail-drawer [open]="drawerOpen()" [title]="editingId ? 'Edit Template' : 'Create Template'" subtitle="Worker Blueprint" (close)="drawerOpen.set(false)">
        <form (ngSubmit)="save()" class="space-y-3 text-xs">
          <div>
            <label class="block font-medium mb-1">Template Name</label>
            <input name="name" [(ngModel)]="form.name" required class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
          </div>
          <div>
            <label class="block font-medium mb-1">Description</label>
            <input name="desc" [(ngModel)]="form.description" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
          </div>
          <div class="grid grid-cols-2 gap-3">
            <div>
              <label class="block font-medium mb-1">Provider</label>
              <select name="prov" [(ngModel)]="form.provider" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-900">
                <option value="agy">agy</option>
                <option value="codex">codex</option>
              </select>
            </div>
            <div>
              <label class="block font-medium mb-1">Base Image</label>
              <input name="img" [(ngModel)]="form.baseImage" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" />
            </div>
          </div>
          <div class="grid grid-cols-2 gap-3">
            <div>
              <label class="block font-medium mb-1">CPU Cores</label>
              <input name="cpu" type="number" step="0.5" [(ngModel)]="form.cpuLimit" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
            </div>
            <div>
              <label class="block font-medium mb-1">Memory (MiB)</label>
              <input name="mem" type="number" [(ngModel)]="form.memoryMiB" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
            </div>
          </div>
          <div>
            <label class="block font-medium mb-1">Packages (comma-separated)</label>
            <input name="pkgs" [(ngModel)]="packagesCsv" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" placeholder="git, nodejs, dotnet, agy, codex" />
          </div>
          <div class="pt-3 flex justify-end gap-2">
            <button type="button" (click)="drawerOpen.set(false)" class="px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700">Cancel</button>
            <button type="submit" class="px-3 py-1.5 rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900 font-medium">Save Template</button>
          </div>
        </form>
      </fc-detail-drawer>
    </div>
  `
})
export class WorkerTemplatesComponent implements OnInit {
  private readonly api = inject(ApiService);
  readonly items = signal<TemplateWrapperDto[]>([]);
  readonly drawerOpen = signal(false);
  readonly message = signal('');
  readonly error = signal('');
  readonly loading = signal(true);
  readonly search = signal('');
  readonly showArchived = signal(false);
  editingId: string | null = null;
  packagesCsv = '';
  form: any = { name: '', description: '', provider: 'agy', baseImage: 'local/awm-worker:v1', cpuLimit: 2, memoryMiB: 4096 };

  readonly filtered = computed(() => {
    const q = this.search().toLowerCase();
    const arch = this.showArchived();
    return this.items().filter(i => (arch || !i.isArchived) &&
      (!q || i.template.name.toLowerCase().includes(q)));
  });

  ngOnInit() { this.load(); }

  async load() {
    this.loading.set(true);
    this.error.set('');
    try {
      this.items.set(await this.api.listTemplates(true));
    } catch (err: any) {
      this.error.set(err?.error?.error || err?.message || 'Failed to load worker templates.');
    } finally {
      this.loading.set(false);
    }
  }

  openNew() {
    this.editingId = null;
    this.form = { name: '', description: '', provider: 'agy', baseImage: 'local/awm-worker:v1', cpuLimit: 2, memoryMiB: 4096 };
    this.packagesCsv = 'git, nodejs';
    this.drawerOpen.set(true);
  }

  openEdit(t: WorkerTemplateDto) {
    this.editingId = t.id;
    this.form = { name: t.name, description: t.description || '', provider: t.provider, baseImage: t.baseImage, cpuLimit: t.cpuLimit, memoryMiB: t.memoryMiB };
    this.packagesCsv = (t.packages || []).join(', ');
    this.drawerOpen.set(true);
  }

  async save() {
    const packages = this.packagesCsv.split(',').map(s => s.trim()).filter(Boolean);
    const payload = { ...this.form, packages };
    if (this.editingId) await this.api.updateTemplate(this.editingId, payload);
    else await this.api.createTemplate(payload);
    this.drawerOpen.set(false);
    this.message.set('Template saved.');
    await this.load();
  }

  async clone(t: WorkerTemplateDto) {
    await this.api.duplicateTemplate(t.id, `${t.name}-copy`);
    this.message.set(`Cloned template '${t.name}'.`);
    await this.load();
  }

  async validate(t: WorkerTemplateDto) {
    const res = await this.api.validateTemplate(t.id);
    this.message.set(res.valid ? `Template '${t.name}' v${res.version} valid.` : `Validation issues: ${res.issues.join(', ')}`);
  }

  async toggleArchive(item: TemplateWrapperDto) {
    await this.api.archiveTemplate(item.template.id, !item.isArchived);
    await this.load();
  }
}
