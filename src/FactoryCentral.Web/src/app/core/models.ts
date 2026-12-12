export interface SessionState {
  authenticated: boolean;
  setupRequired: boolean;
  username?: string | null;
}

export interface ManagedWorkerDto {
  id: string;
  displayName: string;
  provider: string;
  runtimeState: string;
  desiredRuntime: string;
  authState: string;
  safeAccountLabel?: string | null;
  configuredImage: string;
  observedImageId?: string | null;
  containerId?: string | null;
  cpuLimit: number;
  memoryMiB: number;
  workspaceVolumeName: string;
  authVolumeName: string;
  sshEnabled: boolean;
  sshUsername: string;
  sshInternalPort: number;
  sshHostPort?: number | null;
  networkName?: string | null;
  networkAlias?: string | null;
  hostBindAddress?: string | null;
  templateId?: string | null;
  templateName?: string | null;
  templateVersion?: number | null;
  revision: number;
  packages: string[];
  lastError?: string | null;
  createdAtUtc: number;
  updatedAtUtc: number;
  inPool: boolean;
  schedulingEnabled: boolean;
  isPaused: boolean;
  isDraining: boolean;
  activeClaim?: { ownerKind: string; ownerId: string; acquiredAtUtc: number } | null;
  metrics?: { cpuPercent?: number | null; memoryUsageBytes?: number | null; memoryLimitBytes?: number | null; isStale: boolean } | null;
}

export interface TemplateWrapperDto {
  template: WorkerTemplateDto;
  isArchived: boolean;
}

export interface WorkerTemplateDto {
  id: string;
  name: string;
  description?: string | null;
  version: number;
  architecture: string;
  provider: string;
  baseImage: string;
  resolvedImage: string;
  baseImageAvailable: boolean;
  packages: string[];
  cpuLimit: number;
  memoryMiB: number;
  diskMiB?: number | null;
  linuxUser: string;
  shell: string;
  restartPolicy: string;
  healthProbeCommand: string;
  workspacePath: string;
  authStrategy: string;
  cacheStrategy?: string | null;
  defaultEnv: Record<string, string>;
  secretRefs: string[];
  sshEnabled: boolean;
  sshUsername: string;
  networkName: string;
  sshInternalPort: number;
  bindHostLoopback: boolean;
  sshPublicKeys: string[];
  isSeed: boolean;
  usageCount: number;
  createdAtUtc: number;
  updatedAtUtc: number;
}

export interface AiAccountDto {
  id: string;
  displayName: string;
  provider: string;
  subscriptionType?: string | null;
  accountEmail?: string | null;
  supportedModels: string[];
  defaultModel?: string | null;
  defaultEffort?: string | null;
  maxConcurrentExecutions: number;
  activeExecutions: number;
  authStatus: string;
  lastVerifiedAtUtc?: number | null;
  isEnabled: boolean;
  cooldownUntilUtc?: number | null;
  cooldownReason?: string | null;
  notes?: string | null;
  linkedWorkers: { workerId: string; workerName: string; isPrimary: boolean; enabled: boolean; paused: boolean; linkedAtUtc: number }[];
  latestQuota?: QuotaSnapshotDto | null;
  usage24h: { requestCount: number; inputTokens: number; outputTokens: number; dataSource: string };
  usageTotal: { requestCount: number; inputTokens: number; outputTokens: number; dataSource: string };
}

export interface QuotaSnapshotDto {
  id: string;
  accountId?: string | null;
  workerId?: string | null;
  provider: string;
  dataSource: string;
  requestsUsed?: number | null;
  requestsLimit?: number | null;
  tokensInput?: number | null;
  tokensOutput?: number | null;
  primaryRemainingPercent?: number | null;
  secondaryRemainingPercent?: number | null;
  creditsBalance?: number | null;
  primaryResetAtUtc?: number | null;
  secondaryResetAtUtc?: number | null;
  rateLimitStatus: string;
  diagnosticMessage?: string | null;
  capturedAtUtc: number;
}

export interface ProjectConfigView {
  project: {
    id: string;
    name: string;
    url: string;
    defaultBranch: string;
    projectKey: string;
    hasToken: boolean;
    credentialId?: string | null;
    credentialName?: string | null;
    accessMode: string;
    buildCommand?: string | null;
    testCommand?: string | null;
    permissionStatus?: string | null;
    permissionDetail?: string | null;
    workspaceStrategy: string;
    preferredProvider?: string | null;
    preferredModel?: string | null;
    maxConcurrency: number;
    isExecutionEnabled: boolean;
  };
  assignedWorkers: { workerId: string; displayName: string }[];
}

export interface PoolWorkerView {
  worker: {
    workerId: string;
    displayName: string;
    isManagedWorker: boolean;
    host: string;
    port: number;
    network?: string | null;
    username: string;
    workspaceRoot: string;
    sshStatus: string;
    lastCheckedAt?: string | null;
    detail?: string | null;
    schedulingEnabled: boolean;
    isPaused: boolean;
    pausedReason?: string | null;
    isDraining: boolean;
    priority: number;
    supportedModelsJson: string;
    maxConcurrentExecutions: number;
    aiAccountId?: string | null;
  };
  projectIds: string[];
  runtimeState?: string;
  authState?: string;
  dispatchReady?: boolean;
  aiSelection?: { provider: string; model?: string | null; effort?: string | null } | null;
  aiObservation?: {
    provider: string;
    authentication: string;
    version?: string | null;
    account?: string | null;
    subscription?: string | null;
    models: { id: string; name: string; efforts: string[] }[];
    refreshedAt: string;
    error?: string | null;
  } | null;
  activeExecution?: { executionId: string; issueKey: string; status: string; stage: string } | null;
}

export interface TaskExecutionDto {
  executionId: string;
  taskId: string;
  issueKey: string;
  workerId?: string | null;
  workerName?: string | null;
  repositoryId?: string | null;
  repositoryName?: string | null;
  aiAccountId?: string | null;
  provider: string;
  status: string;
  stage: string;
  executionType: string;
  branch?: string | null;
  prUrl?: string | null;
  prNumber?: number | null;
  priority?: number | null;
  scheduledForUtc?: string | null;
  dispatchBlockedReason?: string | null;
  dependencyStatus?: string | null;
  errorMessage?: string | null;
  logs: string;
  createdAt: string;
  startedAt?: string | null;
  finishedAt?: string | null;
  updatedAt: string;
}

export interface IncomingRequirementDto {
  id: string;
  requirementId: string;
  version: number;
  projectId: string;
  schemaVersion: string;
  sourceRepository: string;
  sourceCommit: string;
  knowledgeCommit?: string;
  knowledgeRevision: number;
  publicationPrNumber?: number | null;
  mergeCommitSha?: string | null;
  blobSha?: string | null;
  title: string;
  payloadJson: string;
  payloadHash: string;
  approvalJson: string;
  gitHubPath: string;
  gitHubCommitSha: string;
  gitHubBlobUrl: string;
  publisherIdentity?: string | null;
  provenanceVerified: boolean;
  provenanceDetail?: string | null;
  validationStatus: string;
  validationErrorsJson: string;
  processingState: string;
  supersededByVersion?: number | null;
  supersedesVersion?: number | null;
  taskCount: number;
  attemptCount: number;
  lastError?: string | null;
  discoveredAtUtc: number;
  completedAtUtc?: number | null;
  updatedAtUtc: number;
}

export interface JiraMappingDto {
  id: string;
  projectId: string;
  jiraProjectKey: string;
  epicIssueType: string;
  taskIssueType: string;
  storyIssueType: string;
  subTaskIssueType: string;
  componentsJson: string;
  labelsJson: string;
  initialStatus: string;
  dependencyLinkType: string;
  readyForAiStatus: string;
  readyForAiLabel: string;
  correlationLabelPrefix: string;
  correlationFieldId?: string | null;
  createParentEpic: boolean;
  isActive: boolean;
  validatedAtUtc?: number | null;
  validationDetail?: string | null;
}

export interface SyncEventDto {
  id: string;
  requirementId: string;
  requirementVersion: number;
  eventType: string;
  state: string;
  message: string;
  receiptJson?: string | null;
  createdAtUtc: number;
}
