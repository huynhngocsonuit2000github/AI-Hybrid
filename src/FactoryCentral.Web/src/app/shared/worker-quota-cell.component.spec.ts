import '@angular/compiler';
import { describe, it, expect } from 'vitest';
import { WorkerQuotaCellComponent } from './worker-quota-cell.component';

describe('WorkerQuotaCellComponent', () => {
  it('computes Weekly and 5h remaining quota, tones, disabled state, and reset countdowns', () => {
    const comp = new WorkerQuotaCellComponent();
    const nowSec = Math.floor(Date.now() / 1000);

    comp.observation = {
      provider: 'agy',
      authentication: 'Authenticated',
      models: [],
      refreshedAt: new Date().toISOString(),
      activeModel: 'gemini-helium-high',
      quota: {
        primary: { usedPercent: 0, resetsAt: null, disabled: true },
        secondary: { usedPercent: 100, resetsAt: nowSec + 18 * 3600 + 25 * 60, disabled: false },
        credits: { balance: 0 }
      }
    };

    const windows = comp.windows;
    expect(windows.length).toBe(2);
    expect(windows[0].label).toBe('Weekly');
    expect(windows[0].remainingPercent).toBe(0);
    expect(windows[0].tone).toBe('rose');
    expect(windows[0].resetLabel).toContain('Resets in 18h');

    expect(windows[1].label).toBe('5h');
    expect(windows[1].disabled).toBe(true);
    expect(windows[1].tone).toBe('zinc');

    comp.observation = {
      provider: 'agy',
      authentication: 'Authenticated',
      models: [],
      refreshedAt: new Date().toISOString(),
      quota: {
        primary: { usedPercent: 49, resetsAt: nowSec + 11 * 60, disabled: false },
        secondary: { usedPercent: 85, resetsAt: nowSec + 20 * 3600, disabled: false },
        credits: { balance: 0 }
      }
    };

    const low = comp.windows;
    expect(low[0].remainingPercent).toBe(15);
    expect(low[0].tone).toBe('amber');
    expect(low[1].remainingPercent).toBe(51);
    expect(low[1].tone).toBe('emerald');
  });
});
