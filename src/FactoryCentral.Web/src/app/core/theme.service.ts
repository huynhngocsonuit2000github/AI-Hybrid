import { Injectable, signal } from '@angular/core';

@Injectable({ providedIn: 'root' })
export class ThemeService {
  readonly dark = signal(false);

  constructor() {
    const saved = localStorage.getItem('fc-theme');
    const prefersDark = saved ? saved === 'dark' : window.matchMedia?.('(prefers-color-scheme: dark)').matches;
    this.apply(Boolean(prefersDark));
  }

  toggle() {
    this.apply(!this.dark());
  }

  private apply(isDark: boolean) {
    this.dark.set(isDark);
    localStorage.setItem('fc-theme', isDark ? 'dark' : 'light');
    document.documentElement.classList.toggle('dark', isDark);
  }
}
