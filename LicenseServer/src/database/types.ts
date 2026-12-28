import type { BackupPayload, ImportOptions, ImportResult } from './dataMigration';

export interface LicenseRecord {
  id: string;
  license_key: string;
  customer_name: string;
  edition: string;
  license_type: string;
  max_machines: number;
  allowed_features: string; // JSON string
  max_cameras: number;
  issued_at: string;
  expires_at: string | null;
  status: string; // Active, Suspended, Revoked, Expired
  notes?: string | null;
}

export interface MachineRecord {
  id: string;
  license_id: string;
  machine_fingerprint: string;
  machine_name: string;
  os_version: string;
  app_version: string;
  local_ip: string;
  public_ip: string;
  activated_at: string;
  last_heartbeat: string;
  is_revoked: number; // 0 or 1
  revoked_reason: string | null;
  revoked_at: string | null;
  is_suspended: number; // 0 or 1
  // Joined fields from licenses
  customer_name?: string;
  license_key?: string;
  edition?: string;
  license_status?: string;
}

export interface ClientRegistrationRecord {
  id: string;
  machine_fingerprint: string;
  formatted_machine_code: string;
  machine_name: string;
  os_version: string;
  app_version: string;
  local_ip: string;
  public_ip: string;
  status: 'Pending' | 'Approved' | 'Rejected';
  assigned_license_id: string | null;
  signed_package: string | null;
  registered_at: string;
  last_seen_at: string;
  approved_at: string | null;
  notes?: string | null;
  // Joined fields if approved
  customer_name?: string;
  license_key?: string;
  edition?: string;
}

export interface DashboardStats {
  totalLicenses: number;
  totalMachines: number;
  activeOnlineMachines: number;
  revokedMachines: number;
  pendingRegistrations: number;
}

export interface TableCounts {
  licenses: number;
  machines: number;
  clientRegistrations: number;
  auditLogs: number;
}

export interface AuditLogInput {
  machine_fingerprint?: string;
  license_key?: string;
  action: string;
  ip_address?: string;
  details?: any;
}

export interface RegisterMachineInput {
  license_id: string;
  machine_fingerprint: string;
  machine_name: string;
  os_version: string;
  app_version: string;
  local_ip: string;
  public_ip: string;
}

export interface UpsertRegistrationInput {
  machine_fingerprint: string;
  formatted_machine_code: string;
  machine_name: string;
  os_version?: string;
  app_version?: string;
  local_ip?: string;
  public_ip?: string;
}

export interface ApproveRegistrationOptions {
  license_id?: string;
  customer_name?: string;
  edition?: string;
  license_type?: string;
  expiration_days?: number;
  max_cameras?: number;
  allowed_features?: string[];
  notes?: string;
}

export interface ChangeMachinePlanOptions {
  edition: 'Basic' | 'Pro' | 'Enterprise';
  licenseType: string;
  durationDays?: number;
}

export interface ILicenseDatabase {
  readonly driverName: 'sqlite' | 'postgres';
  ensureInitialized(): Promise<void>;

  // Licenses
  createLicense(license: Omit<LicenseRecord, 'id'>): Promise<LicenseRecord>;
  getLicenseByKey(licenseKey: string): Promise<LicenseRecord | undefined>;
  getLicenseById(id: string): Promise<LicenseRecord | undefined>;
  listLicenses(): Promise<LicenseRecord[]>;
  updateLicenseStatus(licenseId: string, status: string): Promise<void>;
  deleteLicense(licenseId: string): Promise<boolean>;

  // Machines
  getMachine(licenseId: string, machineFingerprint: string): Promise<MachineRecord | undefined>;
  getMachineByFingerprint(machineFingerprint: string): Promise<MachineRecord | undefined>;
  countActiveMachinesForLicense(licenseId: string): Promise<number>;
  registerOrUpdateMachine(data: RegisterMachineInput): Promise<MachineRecord>;
  updateHeartbeat(machineFingerprint: string, publicIp: string, appVersion?: string): Promise<MachineRecord | undefined>;
  setMachineRevoked(machineFingerprint: string, revoked: boolean, reason?: string): Promise<boolean>;
  setMachineSuspended(machineFingerprint: string, suspended: boolean): Promise<boolean>;
  deleteMachine(machineFingerprint: string): Promise<boolean>;
  changeMachinePlan(
    machineFingerprint: string,
    options: ChangeMachinePlanOptions
  ): Promise<{ success: boolean; message: string; package?: any }>;
  listAllMachines(): Promise<MachineRecord[]>;

  // Audit logs & stats
  logAudit(entry: AuditLogInput): Promise<void>;
  getDashboardStats(): Promise<DashboardStats>;

  // Backup / Migration
  exportAllData(): Promise<BackupPayload>;
  importAllData(payload: BackupPayload, options?: ImportOptions): Promise<ImportResult>;
  getTableCounts(): Promise<TableCounts>;

  // Client registrations & 1-click approval
  upsertClientRegistration(
    data: UpsertRegistrationInput
  ): Promise<{ registration: ClientRegistrationRecord; isNew: boolean }>;
  getRegistrationByFingerprint(fingerprint: string): Promise<ClientRegistrationRecord | null>;
  listPendingRegistrations(): Promise<ClientRegistrationRecord[]>;
  getClientRegistrationByFingerprint(fingerprint: string): Promise<ClientRegistrationRecord | undefined>;
  approveClientRegistration(
    registrationId: string,
    options: ApproveRegistrationOptions
  ): Promise<{ success: boolean; package?: any; message?: string }>;
  rejectClientRegistration(registrationId: string, reason?: string): Promise<boolean>;
  resetClientRegistration(machineFingerprint: string): Promise<boolean>;
}

// Thứ tự cột cố định để đảm bảo export/import khớp nhau giữa SQLite, Postgres và các phiên bản.
export const LICENSE_COLUMNS = [
  'id', 'license_key', 'customer_name', 'edition', 'license_type',
  'max_machines', 'allowed_features', 'max_cameras', 'issued_at',
  'expires_at', 'status', 'notes'
] as const;

export const MACHINE_COLUMNS = [
  'id', 'license_id', 'machine_fingerprint', 'machine_name', 'os_version',
  'app_version', 'local_ip', 'public_ip', 'activated_at', 'last_heartbeat',
  'is_revoked', 'revoked_reason', 'revoked_at', 'is_suspended'
] as const;

export const REGISTRATION_COLUMNS = [
  'id', 'machine_fingerprint', 'formatted_machine_code', 'machine_name',
  'os_version', 'app_version', 'local_ip', 'public_ip', 'status',
  'assigned_license_id', 'signed_package', 'registered_at', 'last_seen_at',
  'approved_at', 'notes'
] as const;

// audit_logs.id là AUTOINCREMENT / BIGSERIAL -> không ghi đè id khi phục hồi.
export const AUDIT_COLUMNS = [
  'machine_fingerprint', 'license_key', 'action', 'ip_address', 'details', 'created_at'
] as const;

export const DEMO_LICENSE_KEY = 'V26-ENT-DEMO-2026-8888';

export function getDefaultFeaturesForEdition(edition: string): string[] {
  if (edition === 'Enterprise') {
    return [
      'InspectionEngine', 'HighSpeedCamera', 'PlcBridge', 'OqcScanner',
      'AI_OCR_Industrial', 'LightingController', 'DatabaseIntegration',
      'MultiCameraSupport', 'SurfaceCompare', 'ContourCompare'
    ];
  }
  if (edition === 'Pro') {
    return [
      'InspectionEngine', 'HighSpeedCamera', 'PlcBridge', 'OqcScanner',
      'LightingController', 'DatabaseIntegration'
    ];
  }
  return ['InspectionEngine', 'PlcBridge'];
}
