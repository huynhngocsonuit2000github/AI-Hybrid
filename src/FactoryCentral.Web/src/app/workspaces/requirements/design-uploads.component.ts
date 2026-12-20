import { Component, OnDestroy, OnInit, inject, signal } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { FormsModule } from '@angular/forms';
import { firstValueFrom } from 'rxjs';

interface DesignReceipt {
  state?: string; reason?: string; images?: number; fileCount?: number; verifiedFiles?: number;
  pr?: number; head?: string; mergeCommit?: string; mainCommit?: string; manifestPath?: string;
}
interface DesignJob {
  id: string; projectId: string; designId: string; zipSha256: string; manifestSha256: string;
  repository: string; createdAt: string; state: string; attempts: number; error?: string; receipt?: DesignReceipt;
}

@Component({
  standalone: true,
  imports: [FormsModule],
  template: `
    <div class="space-y-6">
      <header>
        <h1 class="text-2xl font-semibold tracking-tight">Design Artifacts</h1>
        <p class="text-sm text-zinc-500 mt-1">Upload a public-safe design ZIP from ChatGPT. Central validates, publishes a design-only PR, checks CI and verifies the exact bytes.</p>
      </header>
      <section class="rounded-xl border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900 p-5 space-y-4">
        <h2 class="font-semibold">New design package</h2>
        <div class="grid gap-4 md:grid-cols-2">
          <label class="text-sm">Project ID
            <input [(ngModel)]="project" placeholder="project-id" class="mt-1 block w-full rounded-md border border-zinc-300 dark:border-zinc-700 bg-transparent px-3 py-2">
          </label>
          <label class="text-sm">Design ID
            <input [(ngModel)]="design" placeholder="design-id-v1" class="mt-1 block w-full rounded-md border border-zinc-300 dark:border-zinc-700 bg-transparent px-3 py-2">
          </label>
          <label class="text-sm md:col-span-2">Design staging ZIP (max 80 MiB)
            <input type="file" accept=".zip,application/zip" (change)="selectFile($event)" class="mt-1 block w-full rounded-md border border-zinc-300 dark:border-zinc-700 p-2">
          </label>
          <label class="text-sm md:col-span-2">ZIP SHA-256 from preparation checkpoint
            <input [(ngModel)]="zipHash" placeholder="64 lowercase hex characters" class="mt-1 block w-full rounded-md border border-zinc-300 dark:border-zinc-700 bg-transparent px-3 py-2 font-mono text-xs">
          </label>
          <label class="text-sm md:col-span-2">Manifest SHA-256 from preparation checkpoint
            <input [(ngModel)]="manifestHash" placeholder="64 lowercase hex characters" class="mt-1 block w-full rounded-md border border-zinc-300 dark:border-zinc-700 bg-transparent px-3 py-2 font-mono text-xs">
          </label>
        </div>
        <label class="flex items-start gap-2 text-sm">
          <input type="checkbox" [(ngModel)]="publicSafe" class="mt-1">
          <span>I authorize public-safe <strong>design candidate</strong> publication for these exact bytes. No requirement approval, Jira creation or AI execution.</span>
        </label>
        @if (error()) { <p role="alert" class="text-sm text-red-600 dark:text-red-400">{{ error() }}</p> }
        <button type="button" [disabled]="busy() || !valid()" (click)="submit()"
          class="rounded-md bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900 px-4 py-2 text-sm font-medium disabled:opacity-50">
          {{ busy() ? 'Uploading…' : 'Upload & publish design candidate' }}
        </button>
      </section>
      <section class="rounded-xl border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900 p-5 space-y-3">
        <div class="flex items-center justify-between">
          <h2 class="font-semibold">Publication jobs</h2>
          <button (click)="refresh()" type="button" class="text-sm rounded-md border border-zinc-300 dark:border-zinc-700 px-3 py-1.5">Refresh</button>
        </div>
        @if (loadError()) { <p role="alert" class="text-sm text-red-600 dark:text-red-400">{{ loadError() }}</p> }
        @if (!jobs().length) { <p class="text-sm text-zinc-500 p-3">No design uploads yet.</p> }
        @for (job of jobs(); track job.id) {
          <article class="border-t border-zinc-200 dark:border-zinc-800 pt-4 space-y-2">
            <div class="flex flex-wrap items-center justify-between gap-2">
              <div><h3 class="font-medium">{{ job.designId }}</h3><p class="text-xs text-zinc-500">{{ job.projectId }} · {{ job.repository }}</p></div>
              <span class="text-xs font-semibold rounded-full px-2.5 py-1"
                [class]="job.state === 'Published' ? 'bg-emerald-100 text-emerald-800 dark:bg-emerald-900 dark:text-emerald-200' : job.state === 'Blocked' ? 'bg-red-100 text-red-800 dark:bg-red-900 dark:text-red-200' : 'bg-zinc-100 text-zinc-700 dark:bg-zinc-800 dark:text-zinc-300'">{{ job.state }}</span>
            </div>
            <div class="flex flex-wrap gap-2 text-xs text-zinc-500">
              <span>Attempt {{ job.attempts }}</span>
              @if (job.receipt?.state) { <span>· {{ job.receipt?.state }}</span> }
              @if (job.receipt?.images) { <span>· {{ job.receipt?.images }} PNGs</span> }
              @if (job.receipt?.verifiedFiles) { <span>· {{ job.receipt?.verifiedFiles }} files verified</span> }
              @if (job.receipt?.pr) {
                <a class="underline" [href]="prUrl(job)" target="_blank" rel="noopener noreferrer">Design PR #{{ job.receipt?.pr }}</a>
              }
            </div>
            <div class="text-xs break-all font-mono text-zinc-500">Manifest: {{ job.manifestSha256 }}</div>
            @if (job.state === 'Published' && job.receipt?.mergeCommit) {
              <p class="text-xs text-emerald-700 dark:text-emerald-400">Verified merge: {{ job.receipt?.mergeCommit }}</p>
              <p class="text-sm">Return to the assistant with this receipt to prepare the frozen requirement. No requirement has been approved.</p>
            }
            @if (job.error || job.receipt?.reason) { <p class="text-sm text-zinc-600 dark:text-zinc-300 break-words">{{ job.error }} {{ job.receipt?.reason }}</p> }
            <div class="flex gap-2">
              @if (job.state === 'Blocked' || job.state === 'Pending') {
                <button type="button" [disabled]="retrying() === job.id" (click)="retry(job)" class="text-xs rounded-md border border-zinc-300 dark:border-zinc-700 px-3 py-1.5">Retry same package</button>
              }
              @if (job.receipt) {
                <button type="button" (click)="downloadReceipt(job)" class="text-xs rounded-md border border-zinc-300 dark:border-zinc-700 px-3 py-1.5">Download receipt</button>
              }
            </div>
          </article>
        }
      </section>
    </div>
  `
})
export class DesignUploadsComponent implements OnInit, OnDestroy {
  private readonly http = inject(HttpClient);
  private readonly endpoint = '/api/v2/design-uploads';
  private poll?: ReturnType<typeof setInterval>;
  private refreshing = false;
  readonly jobs = signal<DesignJob[]>([]);
  readonly busy = signal(false);
  readonly retrying = signal('');
  readonly error = signal('');
  readonly loadError = signal('');
  project = '';
  design = '';
  zipHash = '';
  manifestHash = '';
  publicSafe = false;
  file: File | null = null;

  ngOnInit() {
    void this.refresh();
    this.poll = setInterval(() => void this.refresh(), 5000);
  }
  ngOnDestroy() { if (this.poll) clearInterval(this.poll); }
  selectFile(event: Event) { this.file = (event.target as HTMLInputElement).files?.[0] ?? null; }
  valid() {
    const slug = /^[a-z0-9][a-z0-9-]{0,79}$/;
    const sha = /^[a-f0-9]{64}$/;
    return this.publicSafe && !!this.file && this.file.size > 0 && this.file.size <= 80 * 1024 * 1024 &&
      slug.test(this.project) && slug.test(this.design) && sha.test(this.zipHash) && sha.test(this.manifestHash);
  }
  async refresh() {
    if (this.refreshing) return;
    this.refreshing = true;
    try { this.jobs.set(await firstValueFrom(this.http.get<DesignJob[]>(this.endpoint))); this.loadError.set(''); }
    catch { this.loadError.set('Could not load design upload jobs.'); }
    finally { this.refreshing = false; }
  }
  async submit() {
    if (!this.valid() || !this.file || this.busy()) return;
    const data = new FormData();
    data.append('package', this.file);
    data.append('projectId', this.project);
    data.append('designId', this.design);
    data.append('zipSha256', this.zipHash);
    data.append('manifestSha256', this.manifestHash);
    data.append('publicSafe', String(this.publicSafe));
    this.busy.set(true);
    this.error.set('');
    try {
      await firstValueFrom(this.http.post<DesignJob>(this.endpoint, data));
      this.publicSafe = false;
      await this.refresh();
    } catch (err: any) { this.error.set(err?.error?.error ?? 'Upload failed. Retry the same exact package.'); }
    finally { this.busy.set(false); }
  }
  async retry(job: DesignJob) {
    this.retrying.set(job.id);
    try { await firstValueFrom(this.http.post(this.endpoint + '/' + encodeURIComponent(job.id) + '/retry', {})); await this.refresh(); }
    catch { this.loadError.set('Retry request failed.'); }
    finally { this.retrying.set(''); }
  }
  prUrl(job: DesignJob) {
    const repo = job.repository.split('/').map(encodeURIComponent).join('/');
    return 'https://github.com/' + repo + '/pull/' + job.receipt?.pr;
  }
  downloadReceipt(job: DesignJob) {
    const url = URL.createObjectURL(new Blob([JSON.stringify(job.receipt, null, 2)], { type: 'application/json' }));
    const a = document.createElement('a');
    a.href = url; a.download = job.designId + '-design-receipt.json'; a.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  }
}
