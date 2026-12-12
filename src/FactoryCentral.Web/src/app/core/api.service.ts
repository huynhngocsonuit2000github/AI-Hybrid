import { Injectable, inject } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';
import {
  AiAccountDto,
  IncomingRequirementDto,
  JiraMappingDto,
  ManagedWorkerDto,
  PoolWorkerView,
  ProjectConfigView,
  SessionState,
  SyncEventDto,
  TemplateWrapperDto
} from './models';

@Injectable({ providedIn: 'root' })
export class ApiService {
  private readonly http = inject(HttpClient);

  // Session & System
  getSession() {
    return firstValueFrom(this.http.get<SessionState>('/api/v1/session'));
  }

  setupAdmin(username: string, password: string) {
    return firstValueFrom(this.http.post<{ authenticated: boolean; username: string }>('/api/v1/session/setup', { username, password }));
  }

  login(username: string, password: string) {
    return firstValueFrom(this.http.post<{ authenticated: boolean; username: string }>('/api/v1/session/login', { username, password }));
  }

  logout() {
    return firstValueFrom(this.http.post('/api/v1/session/logout', {}));
  }

  getOverview() {
    return firstValueFrom(this.http.get<any>('/api/v2/overview'));
  }

  getHealthReady() {
    return firstValueFrom(this.http.get<any>('/health/ready'));
  }

  getSettings() {
    return firstValueFrom(this.http.get<any>('/api/v2/settings'));
  }

  updateGeneralSettings(dispatchPaused: boolean) {
    return firstValueFrom(this.http.put<any>('/api/v2/settings/general', { dispatchPaused }));
  }

  saveJiraSettings(payload: { baseUrl: string; cloudId?: string; email: string; apiToken?: string }) {
    return firstValueFrom(this.http.put<any>('/api/v2/settings/integrations/jira', payload));
  }

  testJiraSettings(payload?: { baseUrl?: string; cloudId?: string; email?: string; apiToken?: string }) {
    return firstValueFrom(this.http.post<{ connected: boolean; displayName?: string; error?: string }>('/api/v2/settings/integrations/jira/test', payload || {}));
  }

  getSystemLogs(limit = 150) {
    return firstValueFrom(this.http.get<{ activity: any[]; intake: any[] }>(`/api/v2/logs?limit=${limit}`));
  }

  // Workers & Templates
  listWorkers() {
    return firstValueFrom(this.http.get<ManagedWorkerDto[]>('/api/v1/workers'));
  }

  getWorker(id: string) {
    return firstValueFrom(this.http.get<any>(`/api/v1/workers/${id}`));
  }

  createWorker(payload: any) {
    return firstValueFrom(this.http.post<any>('/api/v1/workers', payload));
  }

  patchWorker(id: string, payload: { displayName?: string; cpuLimit?: number; memoryMiB?: number }) {
    return firstValueFrom(this.http.patch<any>(`/api/v1/workers/${id}`, payload));
  }

  startWorker(id: string) {
    return firstValueFrom(this.http.post<any>(`/api/v1/workers/${id}/start`, {}));
  }

  stopWorker(id: string) {
    return firstValueFrom(this.http.post<any>(`/api/v1/workers/${id}/stop`, {}));
  }

  restartWorker(id: string) {
    return firstValueFrom(this.http.post<any>(`/api/v1/workers/${id}/restart`, {}));
  }

  deleteWorker(id: string, deleteVolumes = false) {
    return firstValueFrom(this.http.delete<void>(`/api/v1/workers/${id}?deleteVolumes=${deleteVolumes}`));
  }

  getWorkerLogs(id: string) {
    return firstValueFrom(this.http.get<{ stdout: string; stderr: string }>(`/api/v1/workers/${id}/logs`));
  }

  getWorkerOperations(id: string) {
    return firstValueFrom(this.http.get<any[]>(`/api/v1/workers/${id}/operations`));
  }

  getWorkerMetrics(id: string) {
    return firstValueFrom(this.http.get<any>(`/api/v1/workers/${id}/metrics`));
  }

  getWorkerEnvironment(id: string) {
    return firstValueFrom(this.http.get<any>(`/api/v1/workers/${id}/environment`));
  }

  getWorkerConnection(id: string) {
    return firstValueFrom(this.http.get<any>(`/api/v1/workers/${id}/connection`));
  }

  exportWorkerConfig(id: string) {
    return firstValueFrom(this.http.post<any>(`/api/v1/workers/${id}/connection/export`, {}));
  }

  exportWorkerBundle(id: string) {
    return firstValueFrom(this.http.post<any>(`/api/v1/workers/${id}/connection/export-bundle`, {}));
  }

  rotateWorkerSshKey(id: string) {
    return firstValueFrom(this.http.post<any>(`/api/v1/workers/${id}/connection/rotate-key`, {}));
  }

  testWorkerConnectivity(id: string) {
    return firstValueFrom(this.http.post<any>(`/api/v1/workers/${id}/connection/test`, {}));
  }

  probeWorkerAuth(id: string) {
    return firstValueFrom(this.http.get<any>(`/api/v1/workers/${id}/auth`));
  }

  listWorkerWorkspace(id: string, path = '/') {
    return firstValueFrom(this.http.get<any[]>(`/api/v1/workers/${id}/workspace?path=${encodeURIComponent(path)}`));
  }

  previewWorkerWorkspaceFile(id: string, path: string) {
    return firstValueFrom(this.http.get<any>(`/api/v1/workers/${id}/workspace/preview?path=${encodeURIComponent(path)}`));
  }

  mkdirWorkerWorkspace(id: string, path: string) {
    return firstValueFrom(this.http.post<any>(`/api/v1/workers/${id}/workspace/mkdir?path=${encodeURIComponent(path)}`, {}));
  }

  deleteWorkerWorkspace(id: string, path: string) {
    return firstValueFrom(this.http.delete<any>(`/api/v1/workers/${id}/workspace?path=${encodeURIComponent(path)}&confirm=true`));
  }

  getWorkerWorkspaceDownloadUrl(id: string, path: string) {
    return `/api/v1/workers/${id}/workspace/download?path=${encodeURIComponent(path)}`;
  }

  getPackageCatalog() {
    return firstValueFrom(this.http.get<any[]>('/api/v1/workers/packages/catalog'));
  }

  installPackages(workerId: string, packages: string[]) {
    return firstValueFrom(this.http.post<any>(`/api/v1/workers/${workerId}/packages/install`, { packages }));
  }

  listTemplates(includeArchived = true) {
    return firstValueFrom(this.http.get<TemplateWrapperDto[]>(`/api/v1/templates?includeArchived=${includeArchived}`));
  }

  createTemplate(payload: any) {
    return firstValueFrom(this.http.post<any>('/api/v1/templates', payload));
  }

  updateTemplate(id: string, payload: any) {
    return firstValueFrom(this.http.put<any>(`/api/v1/templates/${id}`, payload));
  }

  duplicateTemplate(id: string, name?: string) {
    const q = name ? `?name=${encodeURIComponent(name)}` : '';
    return firstValueFrom(this.http.post<any>(`/api/v1/templates/${id}/duplicate${q}`, {}));
  }

  validateTemplate(id: string) {
    return firstValueFrom(this.http.post<any>(`/api/v1/templates/${id}/validate`, {}));
  }

  archiveTemplate(id: string, archived: boolean) {
    return firstValueFrom(this.http.post<any>(`/api/v1/templates/${id}/archive?archived=${archived}`, {}));
  }

  // AI Accounts & Quota
  listAiAccounts() {
    return firstValueFrom(this.http.get<AiAccountDto[]>('/api/v2/ai-accounts'));
  }

  getAiAccount(id: string) {
    return firstValueFrom(this.http.get<any>(`/api/v2/ai-accounts/${id}`));
  }

  createAiAccount(payload: any) {
    return firstValueFrom(this.http.post<AiAccountDto>('/api/v2/ai-accounts', payload));
  }

  updateAiAccount(id: string, payload: any) {
    return firstValueFrom(this.http.put<AiAccountDto>(`/api/v2/ai-accounts/${id}`, payload));
  }

  deleteAiAccount(id: string) {
    return firstValueFrom(this.http.delete<void>(`/api/v2/ai-accounts/${id}`));
  }

  linkAccountWorker(accountId: string, workerId: string, isPrimary = true) {
    return firstValueFrom(this.http.post<AiAccountDto>(`/api/v2/ai-accounts/${accountId}/workers`, { workerId, isPrimary }));
  }

  unlinkAccountWorker(accountId: string, workerId: string) {
    return firstValueFrom(this.http.delete<void>(`/api/v2/ai-accounts/${accountId}/workers/${workerId}`));
  }

  verifyAiAccount(accountId: string, workerId?: string) {
    const q = workerId ? `?workerId=${encodeURIComponent(workerId)}` : '';
    return firstValueFrom(this.http.post<AiAccountDto>(`/api/v2/ai-accounts/${accountId}/verify${q}`, {}));
  }

  clearAccountCooldown(accountId: string) {
    return firstValueFrom(this.http.post<AiAccountDto>(`/api/v2/ai-accounts/${accountId}/cooldown/clear`, {}));
  }

  setAccountCooldown(accountId: string, minutes: number, reason: string) {
    return firstValueFrom(this.http.post<AiAccountDto>(`/api/v2/ai-accounts/${accountId}/cooldown`, { minutes, reason }));
  }

  getQuotaOverview() {
    return firstValueFrom(this.http.get<any>('/api/v2/quota/overview'));
  }

  // Control Center: Projects, Pool, Queue & Executions
  listProjects() {
    return firstValueFrom(this.http.get<ProjectConfigView[]>('/api/v2/projects'));
  }

  createProject(payload: any) {
    return firstValueFrom(this.http.post<any>('/api/v1/repositories', payload));
  }

  updateProject(id: string, payload: any) {
    return firstValueFrom(this.http.put<any>(`/api/v1/repositories/${id}`, payload));
  }

  verifyProject(id: string) {
    return firstValueFrom(this.http.post<any>(`/api/v1/repositories/${id}/verify`, {}));
  }

  deleteProject(id: string) {
    return firstValueFrom(this.http.delete<void>(`/api/v1/repositories/${id}`));
  }

  listCredentials() {
    return firstValueFrom(this.http.get<any[]>('/api/v1/credentials'));
  }

  createCredential(payload: any) {
    return firstValueFrom(this.http.post<any>('/api/v1/credentials', payload));
  }

  testCredential(id: string) {
    return firstValueFrom(this.http.post<any>(`/api/v1/credentials/${id}/test`, {}));
  }

  deleteCredential(id: string) {
    return firstValueFrom(this.http.delete<void>(`/api/v1/credentials/${id}`));
  }

  listPool() {
    return firstValueFrom(this.http.get<PoolWorkerView[]>('/api/v2/pool'));
  }

  registerManagedToPool(workerId: string) {
    return firstValueFrom(this.http.post<any>(`/api/v2/pool/register-managed/${workerId}`, {}));
  }

  configurePoolWorker(workerId: string, payload: any) {
    return firstValueFrom(this.http.patch<any>(`/api/v2/pool/${workerId}`, payload));
  }

  removeFromPool(workerId: string) {
    return firstValueFrom(this.http.delete<void>(`/api/v2/pool/${workerId}`));
  }

  getQueue() {
    return firstValueFrom(this.http.get<any>('/api/v2/queue'));
  }

  cancelExecution(executionId: string) {
    return firstValueFrom(this.http.post<any>(`/api/v1/jobs/${executionId}/cancel`, {}));
  }

  retryExecution(executionId: string) {
    return firstValueFrom(this.http.post<any>(`/api/v1/jobs/${executionId}/retry`, {}));
  }

  setJobPriority(executionId: string, priority: number) {
    return firstValueFrom(this.http.patch<any>(`/api/v1/jobs/${executionId}/priority`, { priority }));
  }

  getChangeSummary(executionId: string) {
    return firstValueFrom(this.http.get<any>(`/api/v1/change-summaries/${executionId}`));
  }

  // Requirement Sync
  getRequirementOverview(testConnections = false) {
    return firstValueFrom(this.http.get<any>(`/api/v2/requirements/overview?testConnections=${testConnections}`));
  }

  updateRequirementSource(payload: any) {
    return firstValueFrom(this.http.put<any>('/api/v2/requirements/source', payload));
  }

  triggerRequirementSync(validateOnly: boolean) {
    return firstValueFrom(this.http.post<any>('/api/v2/requirements/sync', { validateOnly }));
  }

  pauseRequirementSync() {
    return firstValueFrom(this.http.post<any>('/api/v2/requirements/pause', {}));
  }

  resumeRequirementSync() {
    return firstValueFrom(this.http.post<any>('/api/v2/requirements/resume', {}));
  }

  retryEligibleRequirements() {
    return firstValueFrom(this.http.post<any>('/api/v2/requirements/retry-eligible', {}));
  }

  listIncomingRequirements() {
    return firstValueFrom(this.http.get<IncomingRequirementDto[]>('/api/v2/requirements/incoming'));
  }

  getIncomingRequirementDetail(id: string) {
    return firstValueFrom(this.http.get<any>(`/api/v2/requirements/incoming/${id}`));
  }

  listRequirementEvents(limit = 150) {
    return firstValueFrom(this.http.get<SyncEventDto[]>(`/api/v2/requirements/events?limit=${limit}`));
  }

  listJiraMappings() {
    return firstValueFrom(this.http.get<JiraMappingDto[]>('/api/v2/requirement-mappings'));
  }

  saveJiraMapping(id: string | null, payload: any) {
    return id
      ? firstValueFrom(this.http.put<JiraMappingDto>(`/api/v2/requirement-mappings/${id}`, payload))
      : firstValueFrom(this.http.post<JiraMappingDto>('/api/v2/requirement-mappings', payload));
  }

  validateJiraMapping(id: string) {
    return firstValueFrom(this.http.post<any>(`/api/v2/requirement-mappings/${id}/validate`, {}));
  }

  deleteJiraMapping(id: string) {
    return firstValueFrom(this.http.delete<void>(`/api/v2/requirement-mappings/${id}`));
  }
}
