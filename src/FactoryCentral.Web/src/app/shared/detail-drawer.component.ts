import { Component, EventEmitter, HostListener, Input, Output } from '@angular/core';
import { A11yModule } from '@angular/cdk/a11y';

@Component({
  selector: 'fc-detail-drawer',
  standalone: true,
  imports: [A11yModule],
  template: `
    @if (open) {
      <div class="fixed inset-0 z-50 flex justify-end bg-zinc-950/40" (click)="close.emit()">
        <aside cdkTrapFocus cdkTrapFocusAutoCapture
               role="dialog"
               aria-modal="true"
               [attr.aria-label]="title"
               [class]="'w-full ' + widthClass + ' bg-white dark:bg-zinc-950 border-l border-zinc-200 dark:border-zinc-800 h-full flex flex-col shadow-xl'"
               (click)="$event.stopPropagation()">
          <header class="px-5 py-3.5 border-b border-zinc-200 dark:border-zinc-800 flex items-center justify-between gap-3 shrink-0">
            <div class="min-w-0">
              <div class="text-[11px] font-mono uppercase tracking-wider text-zinc-500 dark:text-zinc-400">{{ subtitle }}</div>
              <h2 class="text-sm font-semibold text-zinc-900 dark:text-zinc-100 truncate">{{ title }}</h2>
            </div>
            <button type="button"
                    (click)="close.emit()"
                    aria-label="Close detail drawer"
                    class="px-2 py-1 text-xs rounded border border-zinc-200 dark:border-zinc-800 text-zinc-600 dark:text-zinc-300 hover:bg-zinc-100 dark:hover:bg-zinc-900">
              Esc
            </button>
          </header>
          <div class="flex-1 overflow-y-auto p-5">
            <ng-content></ng-content>
          </div>
        </aside>
      </div>
    }
  `
})
export class DetailDrawerComponent {
  @Input() open = false;
  @Input() title = '';
  @Input() subtitle = '';
  @Input() widthClass = 'max-w-2xl';
  @Output() close = new EventEmitter<void>();

  @HostListener('document:keydown.escape')
  onEscape() {
    if (this.open) this.close.emit();
  }
}
