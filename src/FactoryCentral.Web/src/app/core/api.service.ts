import { Injectable, inject } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';
import { DeploymentConfiguration, DeploymentJob, DeploymentOptions, DeploymentRuntime, DeploymentTarget } from './deployment.models';
import {
  AiAccountDto,
  IncomingRequirementDto,
  JiraMappingDto,
  KnowledgeSyncJobDto,
  KnowledgeSyncOverviewDto,
  ManagedWorkerDto,
  PoolWorkerView,
  ProjectConfigView,
  ReconciliationPreviewDto,
  SessionState,
  PrDeliveryLifecycleDto,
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

  updateGeneralSettings(
    dispatchPaused?: boolean,
    defaultTaskTimeoutSeconds?: number,
    autoSyncApprovedRequirements?: boolean,
    autoMarkReadyForAi?: boolean,
    concurrencyMode?: string,
    maxConcurrency?: number,
    autoApproveDeployments?: boolean
  ) {
    return firstValueFrom(this.http.put<any>('/api/v2/settings/general', {
      dispatchPaused,
      defaultTaskTimeoutSeconds,
      autoSyncApprovedRequirements,
      autoMarkReadyForAi,
      concurrencyMode,
      maxConcurrency,
      autoApproveDeployments
    }));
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

  listDeployments() {
    return firstValueFrom(this.http.get<DeploymentTarget[]>('/api/v2/deployments'));
  }

  saveDeployment(projectId: string, input: DeploymentOptions) {
    return firstValueFrom(this.http.put<DeploymentConfiguration>(`/api/v2/deployments/projects/${projectId}`, input));
  }

  saveDeploymentSecret(id: string, name: string, value: string) {
    return firstValueFrom(this.http.put<void>(`/api/v2/deployments/${id}/secrets/${encodeURIComponent(name)}`, { value }));
  }

  deploymentHistory(id: string, skip = 0) {
    return firstValueFrom(this.http.get<DeploymentJob[]>(`/api/v2/deployments/${id}/jobs?skip=${skip}&take=20`));
  }

  deploymentJob(id: string) {
    return firstValueFrom(this.http.get<DeploymentJob>(`/api/v2/deployments/jobs/${id}`));
  }

  deploymentRuntime(id: string) {
    return firstValueFrom(this.http.get<DeploymentRuntime>(`/api/v2/deployments/${id}/runtime`));
  }

  queueDeployment(id: string, operation: string, historyJobId?: string) {
    return firstValueFrom(this.http.post<DeploymentJob>(`/api/v2/deployments/${id}/jobs`, {
      operation, historyJobId, idempotencyKey: globalThis.crypto?.randomUUID?.()
    }));
  }

  decideDeploymentPlan(job: DeploymentJob, decision: 'Approve' | 'Reject') {
    return firstValueFrom(this.http.post<DeploymentJob>(`/api/v2/deployments/jobs/${job.id}/approval`, {
      decision, targetCommitSha: job.targetCommitSha
    }));
  }

  cancelDeployment(id: string) {
    return firstValueFrom(this.http.post<void>(`/api/v2/deployments/jobs/${id}/cancel`, {}));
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

  listDeliveries(projectId?: string, issueKey?: string) {
    const params = new URLSearchParams();
    if (projectId) params.set('projectId', projectId);
    if (issueKey) params.set('issueKey', issueKey);
    const qs = params.toString();
    return firstValueFrom(this.http.get<PrDeliveryLifecycleDto[]>(`/api/v2/deliveries${qs ? '?' + qs : ''}`));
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

  getTaskQualityBundle(issueKey: string) {
    return firstValueFrom(this.http.get<any>(`/api/v2/quality-gates/tasks/${encodeURIComponent(issueKey)}`));
  }

  evaluateTaskQualityGates(issueKey: string, phase: 'pre_merge' | 'post_deploy' = 'pre_merge') {
    return firstValueFrom(this.http.post<any>(`/api/v2/quality-gates/tasks/${encodeURIComponent(issueKey)}/evaluate?phase=${phase}`, {}));
  }

  runTaskVisualQa(issueKey: string) {
    return firstValueFrom(this.http.post<any>(`/api/v2/quality-gates/tasks/${encodeURIComponent(issueKey)}/visual-qa`, {}));
  }

  reopenTaskForCorrectiveWork(issueKey: string, reason: string) {
    return firstValueFrom(this.http.post<any>(`/api/v2/quality-gates/tasks/${encodeURIComponent(issueKey)}/reopen`, { reason }));
  }

  getQualityGatesOverview() {
    return firstValueFrom(this.http.get<any>('/api/v2/quality-gates/overview'));
  }

  getRequirementDesignArtifact(requirementDbId: string) {
    return firstValueFrom(this.http.get<any>(`/api/v2/requirements/incoming/${encodeURIComponent(requirementDbId)}/design-artifact`));
  }

  // Requirement Sync
  getRequirementOverview(testConnections = false) {
    return firstValueFrom(this.http.get<any>(`/api/v2/requirements/overview?testConnections=${testConnections}`));
  }

  updateRequirementSource(payload: any) {
    return firstValueFrom(this.http.put<any>('/api/v2/requirements/source', payload));
  }

  triggerRequirementSync(validateOnly: boolean, projectId?: string | null, requirementId?: string | null) {
    return firstValueFrom(this.http.post<any>('/api/v2/requirements/sync', { validateOnly, projectId: projectId || null, requirementId: requirementId || null }));
  }

  dryRunIncomingRequirement(id: string) {
    return firstValueFrom(this.http.post<any>(`/api/v2/requirements/incoming/${id}/dry-run`, {}));
  }

  syncIncomingRequirement(id: string) {
    return firstValueFrom(this.http.post<any>(`/api/v2/requirements/incoming/${id}/sync`, {}));
  }

  pauseRequirementSync() {
    return firstValueFrom(this.http.post<any>('/api/v2/requirements/pause', {}));
  }

  resumeRequirementSync() {
    return firstValueFrom(this.http.post<any>('/api/v2/requirements/resume', {}));
  }

  retryEligibleRequirements(projectId?: string | null) {
    const q = projectId ? `?projectId=${encodeURIComponent(projectId)}` : '';
    return firstValueFrom(this.http.post<any>(`/api/v2/requirements/retry-eligible${q}`, {}));
  }

  listIncomingRequirements(projectId?: string | null) {
    const q = projectId ? `?projectId=${encodeURIComponent(projectId)}` : '';
    return firstValueFrom(this.http.get<IncomingRequirementDto[]>(`/api/v2/requirements/incoming${q}`));
  }

  getIncomingRequirementDetail(id: string) {
    return firstValueFrom(this.http.get<any>(`/api/v2/requirements/incoming/${id}`));
  }

  markRequirementTicketsReadyForAi(id: string, issueKeys: string[]) {
    return firstValueFrom(this.http.post<any>(`/api/v2/requirements/incoming/${id}/ready-for-ai`, { issueKeys }));
  }

  listRequirementEvents(limit = 150, projectId?: string | null) {
    const q = projectId ? `&projectId=${encodeURIComponent(projectId)}` : '';
    return firstValueFrom(this.http.get<SyncEventDto[]>(`/api/v2/requirements/events?limit=${limit}${q}`));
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

  // Phase 3: Onboarding & Knowledge Metadata Sync
  discoverOnboarding(refresh = false, sourceId?: string) {
    const params: string[] = [];
    if (refresh) params.push('refresh=true');
    if (sourceId) params.push(`sourceId=${encodeURIComponent(sourceId)}`);
    const q = params.length > 0 ? `?${params.join('&')}` : '';
    return firstValueFrom(this.http.get<any>(`/api/v2/onboarding/discover${q}`));
  }

  verifyOrCreateGitHubOnboarding(payload: any) {
    return firstValueFrom(this.http.post<any>('/api/v2/onboarding/github/verify-or-create', payload));
  }

  verifyOrCreateJiraOnboarding(payload: any) {
    return firstValueFrom(this.http.post<any>('/api/v2/onboarding/jira/verify-or-create', payload));
  }

  completeOnboarding(payload: any) {
    return firstValueFrom(this.http.post<any>('/api/v2/onboarding/complete', payload));
  }

  syncProjectMetadata(projectId: string) {
    return firstValueFrom(this.http.post<any>(`/api/v2/onboarding/metadata/${encodeURIComponent(projectId)}/sync`, {}));
  }

  // Knowledge Feedback Loop
  getKnowledgeSyncOverview(projectId?: string | null, limit = 100) {
    const params: string[] = [`limit=${limit}`];
    if (projectId) params.push(`projectId=${encodeURIComponent(projectId)}`);
    return firstValueFrom(this.http.get<KnowledgeSyncOverviewDto>(`/api/v2/knowledge-sync/overview?${params.join('&')}`));
  }

  retryKnowledgeSyncJob(jobId: string) {
    return firstValueFrom(this.http.post<KnowledgeSyncJobDto>(`/api/v2/knowledge-sync/jobs/${jobId}/retry`, {}));
  }

  verifyKnowledgeSyncPages(jobId: string) {
    return firstValueFrom(this.http.post<KnowledgeSyncJobDto>(`/api/v2/knowledge-sync/jobs/${jobId}/verify-pages`, {}));
  }

  previewKnowledgeReconciliation(projectId?: string | null) {
    const q = projectId ? `?projectId=${encodeURIComponent(projectId)}` : '';
    return firstValueFrom(this.http.get<ReconciliationPreviewDto>(`/api/v2/knowledge-sync/reconcile/preview${q}`));
  }

  executeKnowledgeReconciliation(projectId?: string | null, mergeCommitShas?: string[]) {
    return firstValueFrom(this.http.post<{ queued: number; jobs: KnowledgeSyncJobDto[] }>('/api/v2/knowledge-sync/reconcile', {
      projectId: projectId || null,
      mergeCommitShas: mergeCommitShas && mergeCommitShas.length > 0 ? mergeCommitShas : null,
      confirmBackfill: true
    }));
  }
}
