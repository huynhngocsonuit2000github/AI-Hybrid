import { Component, EventEmitter, Input, Output } from '@angular/core';
import { FormsModule } from '@angular/forms';

@Component({
  selector: 'fc-auth-gate',
  standalone: true,
  imports: [FormsModule],
  template: `
    <div class="min-h-screen flex items-center justify-center bg-zinc-50 dark:bg-zinc-950 px-4">
      <div class="w-full max-w-sm bg-white dark:bg-zinc-900 border border-zinc-200 dark:border-zinc-800 rounded-lg p-6 shadow-sm">
        <div class="flex items-center justify-between mb-5">
          <div>
            <div class="text-[11px] font-mono uppercase tracking-wider text-zinc-500 dark:text-zinc-400">Factory Central V2.0</div>
            <h1 class="text-base font-semibold text-zinc-900 dark:text-zinc-100 mt-0.5">
              {{ setupRequired ? 'Initialize Administrator' : 'Operator Sign In' }}
            </h1>
          </div>
          <span class="px-2 py-0.5 text-[11px] font-mono rounded bg-zinc-100 dark:bg-zinc-800 text-zinc-600 dark:text-zinc-300 border border-zinc-200 dark:border-zinc-700">
            {{ setupRequired ? 'SETUP' : 'AUTH' }}
          </span>
        </div>

        @if (error) {
          <div class="mb-4 px-3 py-2 rounded text-xs bg-rose-50 dark:bg-rose-950/60 border border-rose-200 dark:border-rose-900 text-rose-700 dark:text-rose-300">
            {{ error }}
          </div>
        }

        <form (ngSubmit)="submit.emit({ username, password, setup: setupRequired })" class="space-y-3.5">
          <div>
            <label class="block text-xs font-medium text-zinc-700 dark:text-zinc-300 mb-1" for="fc-user">Username</label>
            <input id="fc-user" name="username" [(ngModel)]="username" required autocomplete="username"
                   class="w-full px-3 py-1.5 text-sm rounded border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-950 text-zinc-900 dark:text-zinc-100 focus:outline-none focus:border-zinc-500" />
          </div>
          <div>
            <label class="block text-xs font-medium text-zinc-700 dark:text-zinc-300 mb-1" for="fc-pass">
              {{ setupRequired ? 'Password (min 8 chars)' : 'Password' }}
            </label>
            <input id="fc-pass" name="password" type="password" [(ngModel)]="password" required autocomplete="current-password"
                   class="w-full px-3 py-1.5 text-sm rounded border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-950 text-zinc-900 dark:text-zinc-100 focus:outline-none focus:border-zinc-500" />
          </div>
          <button type="submit" [disabled]="busy"
                  class="w-full py-2 px-3 rounded text-xs font-medium bg-zinc-900 text-white hover:bg-zinc-800 dark:bg-zinc-100 dark:text-zinc-900 dark:hover:bg-zinc-200 disabled:opacity-50">
            {{ busy ? 'Authenticating...' : (setupRequired ? 'Create Admin Account' : 'Sign In') }}
          </button>
        </form>
      </div>
    </div>
  `
})
export class AuthGateComponent {
  @Input() setupRequired = false;
  @Input() busy = false;
  @Input() error = '';
  @Output() submit = new EventEmitter<{ username: string; password: string; setup: boolean }>();

  username = 'admin';
  password = '';
}
