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

  private get tone(): 'emerald' | 'sky' | 'amber' | 'rose' | 'zinc' {
    const s = (this.status || '').toLowerCase();
    if (['running', 'authenticated', 'completed', 'synced', 'reconciled', 'ready to sync', 'succeeded', 'connected', 'ok', 'valid', 'pr created', 'reviewed', 'ready', 'ready for dispatch', 'dispatch ready', 'enabled', 'merged', 'ready to merge', 'ready for merge', 'deployed and verified', 'ready-for-merge', 'passed', 'resolvedverified', 'done', 'applied', 'ready-for-ai', 'verified', 'up to date'].includes(s)) {
      return 'emerald';
    }
    if (['preparing', 'coding', 'verifying', 'build verification', 'functional qa', 'visual qa', 'delivering', 'provisioning', 'syncing', 'reconciling', 'synchronizing', 'starting', 'authenticating', 'validating', 'creatingjiraissues', 'linkingdependencies', 'pr updated', 'reviewing', 'fixing', 'resolving conflict', 'in progress', 'processing', 'publishing'].includes(s)) {
      return 'sky';
    }
    if (['queued', 'pending', 'missing', 'stale', 'open', 'fixclaimed', 'pending reconciliation', 'waiting for dependency', 'awaiting requirement reconciliation', 'discovered', 'retrypending', 'retryscheduled', 'paused', 'draining', 'warning', 'cooldown', 'recovery required', 'loginrequired', 'awaiting onboarding', 'ready for review', 'need fix', 'need-fix', 'superseded', 'busy'].includes(s)) {
      return 'amber';
    }
    if (['error', 'failed', 'stillfailing', 'sync failed', 'rejected', 'blocked', 'blocked by failed prerequisite', 'blocked by baseline mismatch', 'no eligible worker', 'ssh auth failed', 'ssh offline', 'ssh key missing', 'ssh host mismatch', 'exhausted', 'expired', 'invalid', 'manualinterventionrequired', 'unreachable', 'conflicted', 'disabled'].includes(s)) {
      return 'rose';
    }
    return 'zinc';
  }

  get badgeClass(): string {
    switch (this.tone) {
      case 'emerald': return 'bg-emerald-50 text-emerald-700 border-emerald-200 dark:bg-emerald-950/50 dark:text-emerald-300 dark:border-emerald-900';
      case 'sky': return 'bg-sky-50 text-sky-700 border-sky-200 dark:bg-sky-950/50 dark:text-sky-300 dark:border-sky-900';
      case 'amber': return 'bg-amber-50 text-amber-700 border-amber-200 dark:bg-amber-950/50 dark:text-amber-300 dark:border-amber-900';
      case 'rose': return 'bg-rose-50 text-rose-700 border-rose-200 dark:bg-rose-950/50 dark:text-rose-300 dark:border-rose-900';
      default: return 'bg-zinc-100 text-zinc-700 border-zinc-200 dark:bg-zinc-800/70 dark:text-zinc-300 dark:border-zinc-700';
    }
  }

  get dotClass(): string {
    switch (this.tone) {
      case 'emerald': return 'bg-emerald-500';
      case 'sky': return 'bg-sky-500';
      case 'amber': return 'bg-amber-500';
      case 'rose': return 'bg-rose-500';
      default: return 'bg-zinc-400';
    }
  }
}
