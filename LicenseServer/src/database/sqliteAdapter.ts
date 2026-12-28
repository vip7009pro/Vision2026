import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { config } from '../config';
import { LicenseCrypto, LicensePayload } from '../crypto/licenseCrypto';
import {
  BackupPayload,
  ImportOptions,
  ImportResult,
  SqliteLikeDb,
  exportDatabase,
  getTableCounts,
  importDatabase
} from './dataMigration';
import {
  ApproveRegistrationOptions,
  AuditLogInput,
  ChangeMachinePlanOptions,
  ClientRegistrationRecord,
  DEMO_LICENSE_KEY,
  DashboardStats,
  ILicenseDatabase,
  LicenseRecord,
  MachineRecord,
  RegisterMachineInput,
  TableCounts,
  UpsertRegistrationInput,
  getDefaultFeaturesForEdition
} from './types';

export class SqliteLicenseDatabase implements ILicenseDatabase {
  public readonly driverName = 'sqlite' as const;
  private db: SqliteLikeDb | null = null;
  private initPromise: Promise<void> | null = null;

  constructor(private readonly dbPath: string = './data/license.db') {}

  public async ensureInitialized(): Promise<void> {
    if (this.db) return;
    if (!this.initPromise) {
      this.initPromise = Promise.resolve()
        .then(() => {
          const dir = path.dirname(this.dbPath);
          if (!fs.existsSync(dir)) {
            fs.mkdirSync(dir, { recursive: true });
          }

          // Load `node:sqlite` động qua biến tên module để tránh bundler Vercel trace nhầm.
          const sqliteModuleName = 'node:sqlite';
          const sqliteModule = require(sqliteModuleName) as { DatabaseSync: new (filePath: string) => SqliteLikeDb };
          this.db = new sqliteModule.DatabaseSync(this.dbPath);
          this.initTables();
          this.seedDefaultDataIfEmpty();
        })
        .catch((err) => {
          this.initPromise = null;
          throw err;
        });
    }
    return this.initPromise;
  }

  private getDb(): SqliteLikeDb {
    if (!this.db) {
      throw new Error('SQLite database chưa được khởi tạo. Hãy gọi ensureInitialized() trước.');
    }
    return this.db;
  }

  private initTables(): void {
    const db = this.getDb();

    db.exec(`
      CREATE TABLE IF NOT EXISTS licenses (
        id TEXT PRIMARY KEY,
        license_key TEXT UNIQUE NOT NULL,
        customer_name TEXT NOT NULL,
        edition TEXT NOT NULL DEFAULT 'Enterprise',
        license_type TEXT NOT NULL DEFAULT 'Perpetual',
        max_machines INTEGER NOT NULL DEFAULT 1,
        allowed_features TEXT NOT NULL,
        max_cameras INTEGER NOT NULL DEFAULT 4,
        issued_at TEXT NOT NULL,
        expires_at TEXT,
        status TEXT NOT NULL DEFAULT 'Active',
        notes TEXT
      );
    `);

    db.exec(`
      CREATE TABLE IF NOT EXISTS machines (
        id TEXT PRIMARY KEY,
        license_id TEXT NOT NULL,
        machine_fingerprint TEXT NOT NULL,
        machine_name TEXT NOT NULL,
        os_version TEXT,
        app_version TEXT,
        local_ip TEXT,
        public_ip TEXT,
        activated_at TEXT NOT NULL,
        last_heartbeat TEXT NOT NULL,
        is_revoked INTEGER NOT NULL DEFAULT 0,
        revoked_reason TEXT,
        revoked_at TEXT,
        is_suspended INTEGER NOT NULL DEFAULT 0,
        FOREIGN KEY(license_id) REFERENCES licenses(id) ON DELETE CASCADE,
        UNIQUE(license_id, machine_fingerprint)
      );
    `);

    db.exec(`
      CREATE TABLE IF NOT EXISTS audit_logs (
        id INTEGER PRIMARY KEY AUTOINCREMENT,
        machine_fingerprint TEXT,
        license_key TEXT,
        action TEXT NOT NULL,
        ip_address TEXT,
        details TEXT,
        created_at TEXT NOT NULL
      );
    `);

    db.exec(`
      CREATE TABLE IF NOT EXISTS client_registrations (
        id TEXT PRIMARY KEY,
        machine_fingerprint TEXT UNIQUE NOT NULL,
        formatted_machine_code TEXT NOT NULL,
        machine_name TEXT NOT NULL,
        os_version TEXT,
        app_version TEXT,
        local_ip TEXT,
        public_ip TEXT,
        status TEXT NOT NULL DEFAULT 'Pending',
        assigned_license_id TEXT,
        signed_package TEXT,
        registered_at TEXT NOT NULL,
        last_seen_at TEXT NOT NULL,
        approved_at TEXT,
        notes TEXT,
        FOREIGN KEY(assigned_license_id) REFERENCES licenses(id) ON DELETE SET NULL
      );
    `);
  }

  private seedDefaultDataIfEmpty(): void {
    const db = this.getDb();
    const count = db.prepare('SELECT COUNT(*) as count FROM licenses').get() as { count: number };
    if (count && Number(count.count) === 0) {
      console.log('Seeding initial demo Enterprise license...');
      const features = getDefaultFeaturesForEdition('Enterprise');
      this.createLicenseSync({
        license_key: DEMO_LICENSE_KEY,
        customer_name: 'Industrial Demo Customer',
        edition: 'Enterprise',
        license_type: 'Perpetual',
        max_machines: 10,
        allowed_features: JSON.stringify(features),
        max_cameras: 8,
        issued_at: new Date().toISOString(),
        expires_at: null,
        status: 'Active',
        notes: 'Demo key for system initial trial'
      });
      console.log(`Demo license created: ${DEMO_LICENSE_KEY} (Allows 10 machines, Perpetual)`);
    }
  }

  private createLicenseSync(license: Omit<LicenseRecord, 'id'>): LicenseRecord {
    const id = crypto.randomUUID();
    this.getDb().prepare(`
      INSERT INTO licenses (
        id, license_key, customer_name, edition, license_type,
        max_machines, allowed_features, max_cameras, issued_at,
        expires_at, status, notes
      ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
    `).run(
      id,
      license.license_key,
      license.customer_name,
      license.edition,
      license.license_type,
      license.max_machines,
      license.allowed_features,
      license.max_cameras,
      license.issued_at,
      license.expires_at,
      license.status,
      license.notes || null
    );
    return { id, ...license };
  }

  // --- LICENSES ---

  public async createLicense(license: Omit<LicenseRecord, 'id'>): Promise<LicenseRecord> {
    await this.ensureInitialized();
    return this.createLicenseSync(license);
  }

  public async getLicenseByKey(licenseKey: string): Promise<LicenseRecord | undefined> {
    await this.ensureInitialized();
    return this.getDb().prepare('SELECT * FROM licenses WHERE license_key = ?').get(licenseKey) as LicenseRecord | undefined;
  }

  public async getLicenseById(id: string): Promise<LicenseRecord | undefined> {
    await this.ensureInitialized();
    return this.getDb().prepare('SELECT * FROM licenses WHERE id = ?').get(id) as LicenseRecord | undefined;
  }

  public async listLicenses(): Promise<LicenseRecord[]> {
    await this.ensureInitialized();
    return this.getDb().prepare('SELECT * FROM licenses ORDER BY issued_at DESC').all() as LicenseRecord[];
  }

  public async updateLicenseStatus(licenseId: string, status: string): Promise<void> {
    await this.ensureInitialized();
    this.getDb().prepare('UPDATE licenses SET status = ? WHERE id = ?').run(status, licenseId);
  }

  public async deleteLicense(licenseId: string): Promise<boolean> {
    await this.ensureInitialized();
    const db = this.getDb();
    const license = await this.getLicenseById(licenseId);
    if (!license) return false;

    const now = new Date().toISOString();
    db.prepare(`
      UPDATE machines SET
        is_revoked = 1,
        revoked_reason = 'License đã bị Quản trị viên xóa hoàn toàn',
        revoked_at = ?
      WHERE license_id = ?
    `).run(now, licenseId);

    db.prepare('DELETE FROM client_registrations WHERE assigned_license_id = ?').run(licenseId);
    const res = db.prepare('DELETE FROM licenses WHERE id = ?').run(licenseId);

    await this.logAudit({
      license_key: license.license_key,
      action: 'ADMIN_DELETE_LICENSE',
      details: { customerName: license.customer_name, edition: license.edition }
    });

    return Number(res.changes) > 0;
  }

  // --- MACHINES ---

  public async getMachine(licenseId: string, machineFingerprint: string): Promise<MachineRecord | undefined> {
    await this.ensureInitialized();
    return this.getDb().prepare(`
      SELECT * FROM machines
      WHERE license_id = ? AND machine_fingerprint = ?
    `).get(licenseId, machineFingerprint) as MachineRecord | undefined;
  }

  public async getMachineByFingerprint(machineFingerprint: string): Promise<MachineRecord | undefined> {
    await this.ensureInitialized();
    return this.getDb().prepare(`
      SELECT m.*, l.customer_name, l.license_key, l.edition
      FROM machines m
      JOIN licenses l ON m.license_id = l.id
      WHERE m.machine_fingerprint = ?
      LIMIT 1
    `).get(machineFingerprint) as MachineRecord | undefined;
  }

  public async countActiveMachinesForLicense(licenseId: string): Promise<number> {
    await this.ensureInitialized();
    const row = this.getDb().prepare(`
      SELECT COUNT(*) as count FROM machines
      WHERE license_id = ? AND is_revoked = 0
    `).get(licenseId) as { count: number };
    return row ? Number(row.count) : 0;
  }

  public async registerOrUpdateMachine(data: RegisterMachineInput): Promise<MachineRecord> {
    await this.ensureInitialized();
    const db = this.getDb();
    const existing = await this.getMachine(data.license_id, data.machine_fingerprint);
    const now = new Date().toISOString();

    if (existing) {
      db.prepare(`
        UPDATE machines SET
          machine_name = ?,
          os_version = ?,
          app_version = ?,
          local_ip = ?,
          public_ip = ?,
          last_heartbeat = ?
        WHERE id = ?
      `).run(
        data.machine_name,
        data.os_version,
        data.app_version,
        data.local_ip,
        data.public_ip,
        now,
        existing.id
      );

      return {
        ...existing,
        machine_name: data.machine_name,
        os_version: data.os_version,
        app_version: data.app_version,
        local_ip: data.local_ip,
        public_ip: data.public_ip,
        last_heartbeat: now
      };
    }

    const id = crypto.randomUUID();
    db.prepare(`
      INSERT INTO machines (
        id, license_id, machine_fingerprint, machine_name,
        os_version, app_version, local_ip, public_ip,
        activated_at, last_heartbeat, is_revoked, is_suspended
      ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, 0, 0)
    `).run(
      id,
      data.license_id,
      data.machine_fingerprint,
      data.machine_name,
      data.os_version,
      data.app_version,
      data.local_ip,
      data.public_ip,
      now,
      now
    );

    return {
      id,
      ...data,
      activated_at: now,
      last_heartbeat: now,
      is_revoked: 0,
      revoked_reason: null,
      revoked_at: null,
      is_suspended: 0
    };
  }

  public async updateHeartbeat(
    machineFingerprint: string,
    publicIp: string,
    appVersion?: string
  ): Promise<MachineRecord | undefined> {
    await this.ensureInitialized();
    const db = this.getDb();
    const now = new Date().toISOString();
    const machine = await this.getMachineByFingerprint(machineFingerprint);
    if (!machine) return undefined;

    if (appVersion) {
      db.prepare(`
        UPDATE machines SET last_heartbeat = ?, public_ip = ?, app_version = ?
        WHERE id = ?
      `).run(now, publicIp, appVersion, machine.id);
    } else {
      db.prepare(`
        UPDATE machines SET last_heartbeat = ?, public_ip = ?
        WHERE id = ?
      `).run(now, publicIp, machine.id);
    }

    return { ...machine, last_heartbeat: now, public_ip: publicIp };
  }

  public async setMachineRevoked(
    machineFingerprint: string,
    revoked: boolean,
    reason?: string
  ): Promise<boolean> {
    await this.ensureInitialized();
    const db = this.getDb();
    const now = new Date().toISOString();
    const result = db.prepare(`
      UPDATE machines SET
        is_revoked = ?,
        revoked_reason = ?,
        revoked_at = ?
      WHERE machine_fingerprint = ?
    `).run(revoked ? 1 : 0, reason || null, revoked ? now : null, machineFingerprint);

    if (revoked) {
      db.prepare(`
        UPDATE client_registrations SET
          status = 'Rejected',
          notes = ?,
          signed_package = null
        WHERE machine_fingerprint = ?
      `).run(reason || 'Thu hồi bởi Quản trị viên', machineFingerprint);
    } else {
      const machine = await this.getMachineByFingerprint(machineFingerprint);
      if (machine) {
        const license = await this.getLicenseById(machine.license_id);
        if (license && license.status === 'Active') {
          const payload: LicensePayload = {
            licenseId: license.id,
            licenseKey: license.license_key,
            customerName: license.customer_name,
            edition: license.edition as 'Basic' | 'Pro' | 'Enterprise',
            machineFingerprint,
            machineName: machine.machine_name || 'Industrial-PC',
            licenseType: (license.license_type as any) || 'Perpetual',
            issuedDateUtc: license.issued_at,
            expirationDateUtc: license.expires_at || null,
            allowedFeatures: license.allowed_features ? JSON.parse(license.allowed_features) : [],
            maxCameraCount: license.max_cameras,
            heartbeatIntervalHours: 1,
            gracePeriodDays: 1
          };
          const signedPackage = LicenseCrypto.signPayload(payload, config.keysDir);
          db.prepare(`
            UPDATE client_registrations SET
              status = 'Approved',
              notes = 'Đã khôi phục bản quyền',
              signed_package = ?
            WHERE machine_fingerprint = ?
          `).run(JSON.stringify(signedPackage), machineFingerprint);
        }
      }
    }

    return Number(result.changes) > 0;
  }

  public async setMachineSuspended(machineFingerprint: string, suspended: boolean): Promise<boolean> {
    await this.ensureInitialized();
    const result = this.getDb().prepare(`
      UPDATE machines SET is_suspended = ?
      WHERE machine_fingerprint = ?
    `).run(suspended ? 1 : 0, machineFingerprint);

    return Number(result.changes) > 0;
  }

  public async deleteMachine(machineFingerprint: string): Promise<boolean> {
    await this.ensureInitialized();
    const db = this.getDb();
    const result = db.prepare('DELETE FROM machines WHERE machine_fingerprint = ?').run(machineFingerprint);
    db.prepare('DELETE FROM client_registrations WHERE machine_fingerprint = ?').run(machineFingerprint);
    return Number(result.changes) > 0;
  }

  public async changeMachinePlan(
    machineFingerprint: string,
    options: ChangeMachinePlanOptions
  ): Promise<{ success: boolean; message: string; package?: any }> {
    await this.ensureInitialized();
    const db = this.getDb();
    const machine = await this.getMachineByFingerprint(machineFingerprint);
    if (!machine) {
      return { success: false, message: 'Không tìm thấy máy trạm tương ứng.' };
    }

    const currentLicense = await this.getLicenseById(machine.license_id);
    if (!currentLicense) {
      return { success: false, message: 'Không tìm thấy license hiện tại của máy trạm.' };
    }

    const now = new Date();
    let newExpiresAt: string | null = null;
    const duration = options.durationDays !== undefined ? options.durationDays : 0;
    if (duration > 0 && options.licenseType !== 'Perpetual') {
      newExpiresAt = new Date(now.getTime() + duration * 86400 * 1000).toISOString();
    }

    const edition = options.edition || currentLicense.edition;
    const licenseType = options.licenseType || (duration > 0 ? 'Trial' : 'Perpetual');
    const features = getDefaultFeaturesForEdition(edition);

    db.prepare(`
      UPDATE licenses SET
        edition = ?,
        license_type = ?,
        expires_at = ?,
        allowed_features = ?
      WHERE id = ?
    `).run(edition, licenseType, newExpiresAt, JSON.stringify(features), currentLicense.id);

    db.prepare(`
      UPDATE machines SET
        is_revoked = 0,
        revoked_reason = null,
        revoked_at = null,
        is_suspended = 0
      WHERE machine_fingerprint = ?
    `).run(machineFingerprint);

    const payload: LicensePayload = {
      licenseId: currentLicense.id,
      licenseKey: currentLicense.license_key,
      customerName: currentLicense.customer_name,
      edition: edition as 'Basic' | 'Pro' | 'Enterprise',
      machineFingerprint,
      machineName: machine.machine_name || 'Industrial-PC',
      licenseType: licenseType as 'Perpetual' | 'Subscription' | 'Trial',
      issuedDateUtc: currentLicense.issued_at,
      expirationDateUtc: newExpiresAt || null,
      allowedFeatures: features,
      maxCameraCount: currentLicense.max_cameras,
      heartbeatIntervalHours: 1,
      gracePeriodDays: 1
    };

    const signedPackage = LicenseCrypto.signPayload(payload, config.keysDir);

    db.prepare(`
      UPDATE client_registrations SET
        status = 'Approved',
        signed_package = ?,
        notes = ?
      WHERE machine_fingerprint = ?
    `).run(
      JSON.stringify(signedPackage),
      `Đã chuyển sang gói ${edition} (${licenseType})`,
      machineFingerprint
    );

    await this.logAudit({
      machine_fingerprint: machineFingerprint,
      license_key: currentLicense.license_key,
      action: 'ADMIN_CHANGE_MACHINE_PLAN',
      details: { edition, licenseType, expiresAt: newExpiresAt }
    });

    return {
      success: true,
      message: `Đã đổi gói thành công sang ${edition} (${licenseType})!`,
      package: signedPackage
    };
  }

  public async listAllMachines(): Promise<MachineRecord[]> {
    await this.ensureInitialized();
    return this.getDb().prepare(`
      SELECT m.*, l.customer_name, l.license_key, l.edition, l.status as license_status
      FROM machines m
      JOIN licenses l ON m.license_id = l.id
      ORDER BY m.last_heartbeat DESC
    `).all() as MachineRecord[];
  }

  // --- AUDIT LOGS & STATS ---

  public async logAudit(entry: AuditLogInput): Promise<void> {
    await this.ensureInitialized();
    const now = new Date().toISOString();
    const detailsJson = entry.details ? JSON.stringify(entry.details) : null;

    this.getDb().prepare(`
      INSERT INTO audit_logs (machine_fingerprint, license_key, action, ip_address, details, created_at)
      VALUES (?, ?, ?, ?, ?, ?)
    `).run(
      entry.machine_fingerprint || null,
      entry.license_key || null,
      entry.action,
      entry.ip_address || null,
      detailsJson,
      now
    );
  }

  public async getDashboardStats(): Promise<DashboardStats> {
    await this.ensureInitialized();
    const db = this.getDb();
    const totalLicenses = Number((db.prepare('SELECT COUNT(*) as c FROM licenses').get() as any)?.c || 0);
    const totalMachines = Number((db.prepare('SELECT COUNT(*) as c FROM machines').get() as any)?.c || 0);
    const revokedMachines = Number((db.prepare('SELECT COUNT(*) as c FROM machines WHERE is_revoked = 1').get() as any)?.c || 0);
    const pendingRegistrations = Number((db.prepare("SELECT COUNT(*) as c FROM client_registrations WHERE status = 'Pending'").get() as any)?.c || 0);

    const twelveHoursAgo = new Date(Date.now() - 12 * 3600 * 1000).toISOString();
    const activeOnlineMachines = Number((db.prepare(`
      SELECT COUNT(*) as c FROM machines
      WHERE is_revoked = 0 AND is_suspended = 0 AND last_heartbeat >= ?
    `).get(twelveHoursAgo) as any)?.c || 0);

    return {
      totalLicenses,
      totalMachines,
      activeOnlineMachines,
      revokedMachines,
      pendingRegistrations
    };
  }

  // --- BACKUP / MIGRATION ---

  public async exportAllData(): Promise<BackupPayload> {
    await this.ensureInitialized();
    return exportDatabase(this.getDb());
  }

  public async importAllData(payload: BackupPayload, options: ImportOptions = {}): Promise<ImportResult> {
    await this.ensureInitialized();
    return importDatabase(this.getDb(), payload, options);
  }

  public async getTableCounts(): Promise<TableCounts> {
    await this.ensureInitialized();
    return getTableCounts(this.getDb());
  }

  // --- CLIENT REGISTRATION & 1-CLICK APPROVAL ---

  public async upsertClientRegistration(
    data: UpsertRegistrationInput
  ): Promise<{ registration: ClientRegistrationRecord; isNew: boolean }> {
    await this.ensureInitialized();
    const db = this.getDb();
    const existing = db.prepare(`
      SELECT * FROM client_registrations WHERE machine_fingerprint = ?
    `).get(data.machine_fingerprint) as ClientRegistrationRecord | undefined;

    const now = new Date().toISOString();

    if (existing) {
      let targetStatus: 'Pending' | 'Approved' | 'Rejected' = existing.status;
      let targetPackage: string | null = existing.signed_package ?? null;
      let targetLicenseId: string | null = existing.assigned_license_id ?? null;
      let targetNotes: string | null = existing.notes ?? null;

      if (existing.status === 'Approved') {
        if (existing.assigned_license_id) {
          const lic = await this.getLicenseById(existing.assigned_license_id);
          if (!lic || lic.status !== 'Active') {
            targetStatus = 'Pending';
            targetPackage = null;
            targetLicenseId = null;
            targetNotes = null;
          }
        } else {
          targetStatus = 'Pending';
          targetPackage = null;
          targetNotes = null;
        }
      }

      const machine = await this.getMachineByFingerprint(data.machine_fingerprint);
      if (existing.status === 'Rejected') {
        if (!machine || machine.is_revoked !== 1) {
          targetStatus = 'Pending';
          targetPackage = null;
          targetLicenseId = null;
          targetNotes = null;
        }
      }

      db.prepare(`
        UPDATE client_registrations
        SET machine_name = ?, os_version = ?, app_version = ?, local_ip = ?, public_ip = ?,
            status = ?, signed_package = ?, assigned_license_id = ?, notes = ?, last_seen_at = ?
        WHERE id = ?
      `).run(
        data.machine_name || existing.machine_name,
        data.os_version || existing.os_version || 'Windows',
        data.app_version || existing.app_version || '2.1.0',
        data.local_ip || existing.local_ip || '127.0.0.1',
        data.public_ip || existing.public_ip || '',
        targetStatus,
        targetPackage,
        targetLicenseId,
        targetNotes,
        now,
        existing.id
      );

      const updated = db.prepare(`
        SELECT r.*, l.customer_name, l.license_key, l.edition
        FROM client_registrations r
        LEFT JOIN licenses l ON r.assigned_license_id = l.id
        WHERE r.id = ?
      `).get(existing.id) as ClientRegistrationRecord;

      return { registration: updated, isNew: false };
    }

    const id = crypto.randomUUID();
    db.prepare(`
      INSERT INTO client_registrations (
        id, machine_fingerprint, formatted_machine_code, machine_name,
        os_version, app_version, local_ip, public_ip, status,
        registered_at, last_seen_at
      ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, 'Pending', ?, ?)
    `).run(
      id,
      data.machine_fingerprint,
      data.formatted_machine_code,
      data.machine_name,
      data.os_version || 'Windows',
      data.app_version || '2.1.0',
      data.local_ip || '127.0.0.1',
      data.public_ip || '',
      now,
      now
    );

    const created = db.prepare(`
      SELECT * FROM client_registrations WHERE id = ?
    `).get(id) as ClientRegistrationRecord;

    await this.logAudit({
      machine_fingerprint: data.machine_fingerprint,
      action: 'CLIENT_AUTO_REGISTERED',
      ip_address: data.public_ip || data.local_ip,
      details: { machine_name: data.machine_name, formatted_code: data.formatted_machine_code }
    });

    return { registration: created, isNew: true };
  }

  public async getRegistrationByFingerprint(fingerprint: string): Promise<ClientRegistrationRecord | null> {
    await this.ensureInitialized();
    const row = this.getDb().prepare(`
      SELECT r.*, l.customer_name, l.license_key, l.edition
      FROM client_registrations r
      LEFT JOIN licenses l ON r.assigned_license_id = l.id
      WHERE r.machine_fingerprint = ?
    `).get(fingerprint) as ClientRegistrationRecord | undefined;

    return row || null;
  }

  public async listPendingRegistrations(): Promise<ClientRegistrationRecord[]> {
    await this.ensureInitialized();
    return this.getDb().prepare(`
      SELECT * FROM client_registrations
      WHERE status = 'Pending'
      ORDER BY last_seen_at DESC
    `).all() as ClientRegistrationRecord[];
  }

  public async getClientRegistrationByFingerprint(fingerprint: string): Promise<ClientRegistrationRecord | undefined> {
    await this.ensureInitialized();
    return this.getDb().prepare(`
      SELECT * FROM client_registrations WHERE machine_fingerprint = ?
    `).get(fingerprint) as ClientRegistrationRecord | undefined;
  }

  public async approveClientRegistration(
    registrationId: string,
    options: ApproveRegistrationOptions
  ): Promise<{ success: boolean; package?: any; message?: string }> {
    await this.ensureInitialized();
    const db = this.getDb();
    const reg = db.prepare(`
      SELECT * FROM client_registrations WHERE id = ?
    `).get(registrationId) as ClientRegistrationRecord | undefined;

    if (!reg) {
      return { success: false, message: 'Không tìm thấy thông tin đăng ký của máy trạm.' };
    }

    const now = new Date();
    const nowIso = now.toISOString();
    let license: LicenseRecord | undefined;

    if (options.license_id && options.license_id !== 'NEW') {
      license = await this.getLicenseById(options.license_id);
      if (!license || license.status !== 'Active') {
        return { success: false, message: 'Khóa bản quyền được chọn không tồn tại hoặc đã bị khóa/hết hạn.' };
      }

      const activeCount = await this.countActiveMachinesForLicense(license.id);
      const isAlreadyOnThisLic = await this.getMachine(license.id, reg.machine_fingerprint);
      if (!isAlreadyOnThisLic && activeCount >= license.max_machines) {
        return {
          success: false,
          message: `Khóa bản quyền [${license.license_key}] đã đạt tối đa số máy cho phép (${license.max_machines} máy). Vui lòng chọn khóa khác hoặc tăng số lượng máy.`
        };
      }
    } else {
      const customerName = options.customer_name?.trim() || `Client - ${reg.machine_name}`;
      const edition = options.edition || 'Enterprise';
      const licenseType = options.expiration_days && options.expiration_days > 0 ? 'Subscription' : 'Perpetual';
      const expiresAt = options.expiration_days && options.expiration_days > 0
        ? new Date(now.getTime() + options.expiration_days * 86400000).toISOString()
        : null;

      const licenseKey = LicenseCrypto.generateLicenseKey('ENT');
      const defaultFeatures = options.allowed_features && options.allowed_features.length > 0
        ? options.allowed_features
        : getDefaultFeaturesForEdition(edition);

      license = await this.createLicense({
        license_key: licenseKey,
        customer_name: customerName,
        edition,
        license_type: licenseType,
        max_machines: 1,
        allowed_features: JSON.stringify(defaultFeatures),
        max_cameras: options.max_cameras || 4,
        issued_at: nowIso,
        expires_at: expiresAt,
        status: 'Active',
        notes: options.notes || `Tự động phê duyệt từ máy trạm ${reg.machine_name}`
      });
    }

    const features: string[] = JSON.parse(license.allowed_features || '[]');
    const payload: LicensePayload = {
      licenseId: license.id,
      licenseKey: license.license_key,
      customerName: license.customer_name,
      edition: (license.edition as 'Basic' | 'Pro' | 'Enterprise') || 'Enterprise',
      machineFingerprint: reg.machine_fingerprint,
      machineName: reg.machine_name,
      licenseType: (license.license_type as any) || 'Perpetual',
      issuedDateUtc: license.issued_at,
      expirationDateUtc: license.expires_at,
      allowedFeatures: features,
      maxCameraCount: license.max_cameras,
      heartbeatIntervalHours: 1,
      gracePeriodDays: 1
    };

    const signedPackage = LicenseCrypto.signPayload(payload, config.keysDir);
    const packageJson = JSON.stringify(signedPackage);

    db.prepare(`
      UPDATE client_registrations
      SET status = 'Approved', assigned_license_id = ?, signed_package = ?, approved_at = ?
      WHERE id = ?
    `).run(license.id, packageJson, nowIso, reg.id);

    await this.registerOrUpdateMachine({
      license_id: license.id,
      machine_fingerprint: reg.machine_fingerprint,
      machine_name: reg.machine_name,
      os_version: reg.os_version,
      app_version: reg.app_version,
      local_ip: reg.local_ip,
      public_ip: reg.public_ip
    });

    await this.logAudit({
      machine_fingerprint: reg.machine_fingerprint,
      license_key: license.license_key,
      action: 'REGISTRATION_APPROVED',
      details: {
        customerName: license.customer_name,
        edition: license.edition,
        licenseType: license.license_type,
        expiresAt: license.expires_at
      }
    });

    return {
      success: true,
      package: signedPackage,
      message: `Phê duyệt và ký số bản quyền máy trạm thành công với khóa [${license.license_key}]!`
    };
  }

  public async rejectClientRegistration(registrationId: string, reason?: string): Promise<boolean> {
    await this.ensureInitialized();
    const db = this.getDb();
    const reg = db.prepare(`
      SELECT * FROM client_registrations WHERE id = ?
    `).get(registrationId) as ClientRegistrationRecord | undefined;

    if (!reg) return false;

    db.prepare(`
      UPDATE client_registrations
      SET status = 'Rejected', notes = ?
      WHERE id = ?
    `).run(reason || 'Bị từ chối bởi Quản trị viên', registrationId);

    await this.logAudit({
      machine_fingerprint: reg.machine_fingerprint,
      action: 'REGISTRATION_REJECTED',
      details: { reason }
    });

    return true;
  }

  public async resetClientRegistration(machineFingerprint: string): Promise<boolean> {
    await this.ensureInitialized();
    const res = this.getDb().prepare('DELETE FROM client_registrations WHERE machine_fingerprint = ?').run(machineFingerprint);
    return Number(res.changes) > 0;
  }
}
