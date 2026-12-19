import { Component, Input } from '@angular/core';
import { NgClass } from '@angular/common';
import { WorkerAiObservationDto, WorkerQuotaBucketDto } from '../core/models';

interface QuotaWindowView {
  label: string;
  remainingPercent: number;
  disabled: boolean;
  resetLabel: string | null;
  tone: 'emerald' | 'amber' | 'rose' | 'zinc';
}

@Component({
  selector: 'fc-worker-quota-cell',
  standalone: true,
  imports: [NgClass],
  template: `
    @if (windows.length > 0) {
      <div class="space-y-1.5 min-w-[135px] max-w-[175px]">
        @for (w of windows; track w.label) {
          <div class="space-y-0.5">
            <div class="flex items-center justify-between gap-2 text-[11px] font-mono leading-tight">
              <span class="text-zinc-500 dark:text-zinc-400">{{ w.label }}</span>
              @if (w.disabled) {
                <span class="text-zinc-400 dark:text-zinc-500">Paused</span>
              } @else {
                <span class="font-semibold" [ngClass]="textToneClass(w.tone)">{{ w.remainingPercent }}% left</span>
              }
            </div>
            @if (!w.disabled) {
              <div class="h-1.5 w-full rounded-full bg-zinc-200 dark:bg-zinc-800 overflow-hidden">
                <div class="h-full rounded-full transition-all duration-300"
                     [ngClass]="barToneClass(w.tone)"
                     [style.width.%]="w.remainingPercent"></div>
              </div>
            }
            @if (w.resetLabel) {
              <div class="text-[10px] font-mono text-zinc-400 dark:text-zinc-500 leading-tight">{{ w.resetLabel }}</div>
            }
          </div>
        }
        @if (creditsBalance !== null && creditsBalance > 0) {
          <div class="text-[10px] font-mono text-sky-600 dark:text-sky-400">Credits: {{ creditsBalance }}</div>
        }
        @if (observation?.activeModel) {
          <div class="text-[10px] font-mono text-zinc-400 dark:text-zinc-500 truncate" [title]="observation?.activeModel || ''">
            {{ observation?.activeModel }}
          </div>
        }
      </div>
    } @else if (observation?.error) {
      <div class="text-[11px] text-rose-600 dark:text-rose-400 max-w-[190px] break-words">{{ observation?.error }}</div>
    } @else {
      <span class="text-[11px] font-mono text-zinc-400 dark:text-zinc-500">Pending probe</span>
    }
  `
})
export class WorkerQuotaCellComponent {
  @Input() observation?: WorkerAiObservationDto | null;

  get creditsBalance(): number | null {
    const b = this.observation?.quota?.credits?.balance;
    return typeof b === 'number' ? b : null;
  }

  get windows(): QuotaWindowView[] {
    const quota = this.observation?.quota;
    if (!quota) return [];
    const nowMs = Date.now();
    const list: QuotaWindowView[] = [];
    if (quota.secondary) {
      list.push(this.toWindow('Weekly', quota.secondary, nowMs));
    }
    if (quota.primary) {
      list.push(this.toWindow('5h', quota.primary, nowMs));
    }
    return list;
  }

  private toWindow(label: string, bucket: WorkerQuotaBucketDto, nowMs: number): QuotaWindowView {
    const disabled = !!bucket.disabled;
    const resetsMs = typeof bucket.resetsAt === 'number' && bucket.resetsAt > 0 ? bucket.resetsAt * 1000 : null;
    const resetElapsed = resetsMs !== null && resetsMs <= nowMs;
    const used = typeof bucket.usedPercent === 'number' ? bucket.usedPercent : 0;
    const remainingPercent = resetElapsed ? 100 : Math.max(0, Math.min(100, Math.round(100 - used)));

    let resetLabel: string | null = null;
    if (resetsMs !== null) {
      resetLabel = resetElapsed ? 'Reset due (refreshing)' : `Resets in ${this.formatRemaining(resetsMs - nowMs)}`;
    }

    const tone: QuotaWindowView['tone'] = disabled
      ? 'zinc'
      : remainingPercent <= 0
        ? 'rose'
        : remainingPercent <= 20
          ? 'amber'
          : 'emerald';

    return { label, remainingPercent, disabled, resetLabel, tone };
  }

  private formatRemaining(diffMs: number): string {
    const totalMinutes = Math.max(1, Math.floor(diffMs / 60000));
    const days = Math.floor(totalMinutes / (60 * 24));
    const hours = Math.floor((totalMinutes % (60 * 24)) / 60);
    const mins = totalMinutes % 60;
    if (days > 0) return hours > 0 ? `${days}d ${hours}h` : `${days}d`;
    if (hours > 0) return mins > 0 ? `${hours}h ${mins}m` : `${hours}h`;
    return `${mins}m`;
  }

  textToneClass(tone: QuotaWindowView['tone']): string {
    switch (tone) {
      case 'rose': return 'text-rose-600 dark:text-rose-400';
      case 'amber': return 'text-amber-600 dark:text-amber-400';
      case 'emerald': return 'text-emerald-600 dark:text-emerald-400';
      default: return 'text-zinc-500 dark:text-zinc-400';
    }
  }

  barToneClass(tone: QuotaWindowView['tone']): string {
    switch (tone) {
      case 'rose': return 'bg-rose-500';
      case 'amber': return 'bg-amber-500';
      case 'emerald': return 'bg-emerald-500';
      default: return 'bg-zinc-400';
    }
  }
}
