import { HttpInterceptorFn } from '@angular/common/http';

function readCookie(name: string): string | null {
  const escaped = name.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const match = document.cookie.match(new RegExp(`(?:^|; )${escaped}=([^;]*)`));
  return match ? decodeURIComponent(match[1]) : null;
}

export const csrfInterceptor: HttpInterceptorFn = (req, next) => {
  const mutating = req.method !== 'GET' && req.method !== 'HEAD' && req.method !== 'OPTIONS';
  const xsrf = mutating ? readCookie('XSRF-TOKEN') : null;
  const cloned = req.clone({
    withCredentials: true,
    setHeaders: xsrf ? { 'X-XSRF-TOKEN': xsrf } : {}
  });
  return next(cloned);
};
