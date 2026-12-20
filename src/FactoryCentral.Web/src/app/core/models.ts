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
  pausedReason?: string | null;
  createdAtUtc: number;
  updatedAtUtc: number;
  inPool: boolean;
  sshStatus?: string | null;
  sshDetail?: string | null;
  schedulingEnabled: boolean;
  isPaused: boolean;
  isDraining: boolean;
  dispatchReady?: boolean;
  schedulingState?: string;
  eligibilityState?: string;
  eligibilityReason?: string;
  aiSelection?: { provider: string; model?: string | null; effort?: string | null } | null;
  aiObservation?: WorkerAiObservationDto | null;
  activeClaim?: { ownerKind: string; ownerId: string; acquiredAtUtc: number } | null;
  activeExecution?: { executionId: string; issueKey: string; executionType: string; status: string; stage: string } | null;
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
    knowledgeProjectId?: string | null;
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
  schedulingState?: string;
  eligibilityState?: string;
  eligibilityReason?: string;
  hasCapacity?: boolean;
  idleCategory?: string | null;
  idleReason?: string | null;
  aiSelection?: { provider: string; model?: string | null; effort?: string | null } | null;
  aiObservation?: WorkerAiObservationDto | null;
  activeExecution?: { executionId: string; issueKey: string; status: string; stage: string } | null;
}

export interface WorkerQuotaBucketDto {
  usedPercent?: number | null;
  resetsAt?: number | null;
  disabled?: boolean | null;
}

export interface WorkerAiQuotaDto {
  primary?: WorkerQuotaBucketDto | null;
  secondary?: WorkerQuotaBucketDto | null;
  credits?: { balance?: number | null } | null;
}

export interface WorkerAiObservationDto {
  provider: string;
  authentication: string;
  version?: string | null;
  account?: string | null;
  subscription?: string | null;
  models: { id: string; name: string; efforts: string[] }[];
  quota?: WorkerAiQuotaDto | null;
  refreshedAt: string;
  error?: string | null;
  activeModel?: string | null;
  activeEffort?: string | null;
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

export interface PrAuditEventDto {
  id: number;
  timestamp: string;
  level: string;
  outcome: string;
  message: string;
  success: boolean;
}

export interface PrDeliveryLifecycleDto {
  taskId: string;
  issueKey: string;
  repositoryId: string;
  repositoryName?: string | null;
  branch: string;
  prNumber: number;
  prUrl: string;
  commitSha: string;
  remoteCommitSha: string;
  prStatus: string;
  reviewVerdict?: string | null;
  reviewCount: number;
  fixCount: number;
  conflictAttemptCount: number;
  latestReviewComment?: string | null;
  latestWorkerName?: string | null;
  fixStatus?: string | null;
  conflictStatus?: string | null;
  createdAt: string;
  mergedAt?: string | null;
  closedWithoutMergeAt?: string | null;
  updatedAt: string;
  auditEvents: PrAuditEventDto[];
  pipelineStage?: string | null;
  latestGateDecision?: string | null;
  retryCount?: number;
  maxRetryLimit?: number;
  blockedReason?: string | null;
  deployedVerifiedAt?: string | null;
}

export interface QualityGateItemDto {
  gateName: string;
  status: string;
  mandatory: boolean;
  summary: string;
  evidenceLink?: string | null;
  headSha: string;
  payloadHash: string;
  evaluatedAtUtc: string;
}

export interface QualityGateRunDto {
  id: string;
  taskId: string;
  issueKey: string;
  prNumber: number;
  prUrl: string;
  headSha: string;
  baseSha: string;
  requirementId: string;
  requirementVersion: number;
  payloadHash: string;
  evaluationPhase: string;
  overallDecision: string;
  pipelineStage: string;
  mergeEligible: boolean;
  doneEligible: boolean;
  isStale: boolean;
  staleReason?: string | null;
  gatesJson: string;
  blockingReasonsJson: string;
  createdAtUtc: string;
  updatedAtUtc: string;
}

export interface ReviewFindingDto {
  id: string;
  findingCode: string;
  taskId: string;
  issueKey: string;
  prNumber: number;
  headSha: string;
  reviewRound: number;
  acceptanceCriterion: string;
  severity: string;
  mandatory: boolean;
  title: string;
  summary: string;
  evidence: string;
  affectedFilesJson: string;
  resolutionStatus: string;
  verificationResult?: string | null;
  verifiedByReviewerId?: string | null;
  createdAtUtc: string;
  resolvedAtUtc?: string | null;
}

export interface VisualQaScreenshotItemDto {
  caseId: string;
  state: string;
  viewport: string;
  theme: string;
  fileName: string;
  referenceFileName?: string | null;
  sha256: string;
  passed: boolean;
  maxGeometryDeltaPx: number;
  consoleErrorCount: number;
  apiFailureCount: number;
  overflowPx: number;
  error?: string | null;
}

export interface VisualQaRunDto {
  id: string;
  taskId: string;
  issueKey: string;
  headSha: string;
  baseSha: string;
  requirementId: string;
  payloadHash: string;
  targetName: string;
  specSha256: string;
  referenceSha256: string;
  developerWorkerId: string;
  reviewerId: string;
  independentReview: boolean;
  status: string;
  totalCases: number;
  passedCases: number;
  failedCases: number;
  artifactDir?: string | null;
  screenshotManifestJson: string;
  summary?: string | null;
  failureReasonsJson: string;
  designArtifactId?: string | null;
  designArtifactSource?: string | null;
  designArtifactHash?: string | null;
  deviationsJson?: string | null;
  screenResultsJson?: string | null;
  multimodalComparisonJson?: string | null;
  screensExpected?: number;
  screensVerified?: number;
  imagesCompared?: number;
  isStale: boolean;
  staleReason?: string | null;
  createdAtUtc: string;
  completedAtUtc?: string | null;
}

export interface DesignArtifactAssetDto {
  id: string;
  screenId: string;
  assetId: string;
  role: string;
  repoPath: string;
  mediaType: string;
  sizeBytes: number;
  viewport: string;
  width?: number | null;
  height?: number | null;
  theme: string;
  state: string;
  sha256: string;
  immutableBlobUrl?: string | null;
  url: string;
}

export interface ApprovedDesignArtifactDto {
  id: string;
  requirementId: string;
  requirementVersion: number;
  payloadHash: string;
  projectId: string;
  targetId: string;
  artifactSource: string;
  isUiProject: boolean;
  uiFrameworkHint: string;
  appArchetype: string;
  brandName: string;
  designVersion?: string | null;
  manifestPath?: string | null;
  manifestSha256?: string | null;
  artifactBundleSha256?: string | null;
  assetCount?: number;
  totalAssetBytes?: number;
  hasImageAssets?: boolean;
  hasHtmlPrototype?: boolean;
  designSpecSha256: string;
  referenceHtmlSha256: string;
  routesJson: string;
  componentSpecsJson: string;
  acceptanceCriteriaJson: string;
  manifestJson?: string | null;
  assets?: DesignArtifactAssetDto[];
  previewUrl?: string;
}

export interface EngineeringFeedbackEntryDto {
  id: string;
  issueKey: string;
  category: string;
  severity: string;
  summary: string;
  guidanceForNextAttempt: string;
  recurrenceCount: number;
  updatedAtUtc: string;
}

export interface TaskQualityBundleDto {
  issueKey: string;
  taskId: string;
  pipelineStage: string;
  retryCount: number;
  maxRetryLimit: number;
  blockedReason?: string | null;
  latestGateRun?: QualityGateRunDto | null;
  gateHistory: QualityGateRunDto[];
  reviewFindings: ReviewFindingDto[];
  latestVisualQa?: VisualQaRunDto | null;
  visualQaHistory: VisualQaRunDto[];
  engineeringFeedback: EngineeringFeedbackEntryDto[];
  designArtifact?: ApprovedDesignArtifactDto | null;
}

export interface TicketExecutionGroup {
  key: string;
  taskId: string;
  issueKey: string;
  repositoryName?: string | null;
  branch?: string | null;
  prUrl?: string | null;
  prNumber?: number | null;
  latestStatus: string;
  latestVerdict?: string | null;
  workerName?: string | null;
  provider: string;
  updatedAt: string;
  runCount: number;
  executions: TaskExecutionDto[];
  delivery: PrDeliveryLifecycleDto | null;
}

export const TICKET_STATUS_FILTER_OPTIONS = [
  'Coding',
  'Build Verification',
  'Functional QA',
  'Visual QA',
  'Fixing',
  'Ready for Merge',
  'Deployed and Verified',
  'Blocked',
  'Merged',
  'Ready to Merge',
  'Need Fix',
  'Verification Blocked',
  'Reviewing',
  'Conflicted',
  'Resolving Conflict',
  'Closed',
  'PR Created',
  'PR Updated',
  'Reviewed',
  'Queued',
  'Preparing',
  'Verifying',
  'Delivering',
  'Failed',
  'Recovery Required',
  'Cancelled'
] as const;

export function groupExecutionsByTicket(
  executions: TaskExecutionDto[],
  deliveries: PrDeliveryLifecycleDto[],
  deliveryStatuses: Record<string, string>,
  reviewVerdicts: Record<string, string>
): TicketExecutionGroup[] {
  const byTicket = new Map<string, TaskExecutionDto[]>();
  for (const e of executions) {
    const k = e.issueKey || e.taskId || e.executionId;
    const list = byTicket.get(k);
    if (list) list.push(e);
    else byTicket.set(k, [e]);
  }

  const deliveryByKey = new Map<string, PrDeliveryLifecycleDto>();
  for (const d of deliveries) {
    if (d.issueKey) deliveryByKey.set(d.issueKey, d);
    if (d.taskId && !deliveryByKey.has(d.taskId)) deliveryByKey.set(d.taskId, d);
    if (!byTicket.has(d.issueKey)) byTicket.set(d.issueKey, []);
  }

  const groups: TicketExecutionGroup[] = [];
  for (const [key, list] of byTicket.entries()) {
    const sorted = [...list].sort((a, b) =>
      (b.updatedAt || b.createdAt).localeCompare(a.updatedAt || a.createdAt)
    );
    const latestExec = sorted[0] || null;
    const delivery =
      deliveryByKey.get(key) ||
      (latestExec ? deliveryByKey.get(latestExec.taskId) : undefined) ||
      null;

    const taskId = delivery?.taskId || latestExec?.taskId || key;
    const latestStatus =
      delivery?.prStatus ||
      (latestExec ? deliveryStatuses[latestExec.taskId] : undefined) ||
      latestExec?.status ||
      'PR Created';
    const latestVerdict =
      delivery?.reviewVerdict ||
      (latestExec ? reviewVerdicts[latestExec.executionId] : undefined) ||
      null;
    const updatedAt = [
      delivery?.mergedAt,
      delivery?.updatedAt,
      latestExec?.updatedAt,
      latestExec?.createdAt
    ]
      .filter((v): v is string => !!v)
      .sort((a, b) => b.localeCompare(a))[0] || '';

    groups.push({
      key,
      taskId,
      issueKey: delivery?.issueKey || latestExec?.issueKey || key,
      repositoryName: delivery?.repositoryName || sorted.find(e => !!e.repositoryName)?.repositoryName || null,
      branch: delivery?.branch || sorted.find(e => !!e.branch)?.branch || null,
      prUrl: delivery?.prUrl || sorted.find(e => !!e.prUrl)?.prUrl || null,
      prNumber: delivery?.prNumber || sorted.find(e => !!e.prNumber)?.prNumber || null,
      latestStatus,
      latestVerdict,
      workerName: latestExec?.workerName || delivery?.latestWorkerName || null,
      provider: latestExec?.provider || 'agy',
      updatedAt,
      runCount: sorted.length,
      executions: sorted,
      delivery
    });
  }

  return groups.sort((a, b) => b.updatedAt.localeCompare(a.updatedAt));
}

export function filterTicketGroups(
  groups: TicketExecutionGroup[],
  search: string,
  statusFilter: string
): TicketExecutionGroup[] {
  const q = search.trim().toLowerCase();
  const st = statusFilter;
  return groups.filter(g => {
    if (st && g.latestStatus !== st && g.delivery?.pipelineStage !== st && !g.executions.some(e => e.status === st)) {
      return false;
    }
    if (!q) return true;
    return (
      g.issueKey.toLowerCase().includes(q) ||
      (g.branch || '').toLowerCase().includes(q) ||
      (g.workerName || '').toLowerCase().includes(q) ||
      (g.repositoryName || '').toLowerCase().includes(q) ||
      g.latestStatus.toLowerCase().includes(q)
    );
  });
}

export interface IncomingRequirementDto {
  id: string;
  requirementId: string;
  version: number;
  projectId: string;
  schemaVersion: string;
  sourceRepository: string;
  sourceBranch?: string;
  sourceCommit: string;
  resolvedSourceRepository?: string | null;
  resolvedSourceBranch?: string | null;
  resolvedSourceCommit?: string | null;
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
  unifiedStatus?: string;
  reviewedDryRunFingerprint?: string | null;
  reviewedAtUtc?: number | null;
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

export interface KnowledgeSyncJobDto {
  id: string;
  projectId: string;
  repositoryId: string;
  proposalId?: string | null;
  requirementVersion?: number | null;
  jiraTicketId: string;
  taskId?: string | null;
  executionId?: string | null;
  repository: string;
  pullRequestNumber: number;
  pullRequestUrl?: string | null;
  mergeCommitSha: string;
  knowledgeCommitSha?: string | null;
  knowledgePullRequestNumber?: number | null;
  knowledgePullRequestUrl?: string | null;
  status: string;
  jiraSyncStatus: string;
  jiraSyncError?: string | null;
  triggerSource: string;
  changedSections: string[];
  summaryNote?: string | null;
  pagesVerified: boolean;
  pagesStatus?: string | null;
  retryCount: number;
  nextRetryAtUtc?: number | null;
  lastError?: string | null;
  createdAt: string;
  completedAt?: string | null;
}

export interface KnowledgeSyncOverviewDto {
  pendingCount: number;
  processingCount: number;
  completedCount: number;
  failedCount: number;
  retryScheduledCount: number;
  skippedCount: number;
  unsyncedMergedCount: number;
  jiraSnapshotsPendingCount: number;
  jiraSnapshotsFailedCount: number;
  lastJiraSnapshotAt?: number | null;
  lastSuccessfulSync?: KnowledgeSyncJobDto | null;
  knowledgeRepositoryUrl?: string | null;
  jobs: KnowledgeSyncJobDto[];
}

export interface ReconciliationPreviewItemDto {
  projectId: string;
  repositoryId: string;
  jiraTicketId: string;
  pullRequestNumber: number;
  pullRequestUrl?: string | null;
  mergeCommitSha: string;
  mergedAt: string;
  targetFiles: string[];
  affectedSections: string[];
  hasChangeSummary: boolean;
  publicDisclosureAllowed: boolean;
  publicSourceAllowed: boolean;
  note: string;
}

export interface ReconciliationPreviewDto {
  projectId?: string | null;
  totalCandidateCount: number;
  items: ReconciliationPreviewItemDto[];
  targetFilesSummary: string[];
  affectedSectionsSummary: string[];
}
