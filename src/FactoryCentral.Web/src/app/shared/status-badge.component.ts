import { Component, Input } from '@angular/core';
import { NgClass } from '@angular/common';

@Component({
  selector: 'fc-status-badge',
  standalone: true,
  imports: [NgClass],
  template: `
    <span class="inline-flex items-center gap-1.5 px-2 py-0.5 rounded text-[11px] font-medium border"
          [ngClass]="badgeClass">
      <span class="w-1.5 h-1.5 rounded-full" [ngClass]="dotClass"></span>
      {{ label || status || 'Unknown' }}
    </span>
  `
})
export class StatusBadgeComponent {
  @Input() status = '';
  @Input() label = '';

  get badgeClass(): string {
    const s = (this.status || '').toLowerCase();
    if (['running', 'authenticated', 'completed', 'succeeded', 'connected', 'ok', 'valid', 'pr created', 'reviewed', 'ready'].includes(s)) {
      return 'bg-emerald-50 text-emerald-700 border-emerald-200 dark:bg-emerald-950/50 dark:text-emerald-300 dark:border-emerald-900';
    }
    if (['preparing', 'coding', 'verifying', 'delivering', 'provisioning', 'starting', 'authenticating', 'validating', 'creatingjiraissues', 'linkingdependencies'].includes(s)) {
      return 'bg-sky-50 text-sky-700 border-sky-200 dark:bg-sky-950/50 dark:text-sky-300 dark:border-sky-900';
    }
    if (['queued', 'pending', 'discovered', 'retrypending', 'paused', 'draining', 'warning', 'cooldown', 'recovery required', 'loginrequired'].includes(s)) {
      return 'bg-amber-50 text-amber-700 border-amber-200 dark:bg-amber-950/50 dark:text-amber-300 dark:border-amber-900';
    }
    if (['error', 'failed', 'rejected', 'blocked', 'exhausted', 'expired', 'invalid', 'manualinterventionrequired', 'unreachable'].includes(s)) {
      return 'bg-rose-50 text-rose-700 border-rose-200 dark:bg-rose-950/50 dark:text-rose-300 dark:border-rose-900';
    }
    return 'bg-zinc-100 text-zinc-700 border-zinc-200 dark:bg-zinc-800/70 dark:text-zinc-300 dark:border-zinc-700';
  }

  get dotClass(): string {
    const s = (this.status || '').toLowerCase();
    if (['running', 'authenticated', 'completed', 'succeeded', 'connected', 'ok', 'valid', 'pr created', 'reviewed', 'ready'].includes(s)) {
      return 'bg-emerald-500';
    }
    if (['preparing', 'coding', 'verifying', 'delivering', 'provisioning', 'starting', 'authenticating', 'validating', 'creatingjiraissues', 'linkingdependencies'].includes(s)) {
      return 'bg-sky-500';
    }
    if (['queued', 'pending', 'discovered', 'retrypending', 'paused', 'draining', 'warning', 'cooldown', 'recovery required', 'loginrequired'].includes(s)) {
      return 'bg-amber-500';
    }
    if (['error', 'failed', 'rejected', 'blocked', 'exhausted', 'expired', 'invalid', 'manualinterventionrequired', 'unreachable'].includes(s)) {
      return 'bg-rose-500';
    }
    return 'bg-zinc-400';
  }
}
