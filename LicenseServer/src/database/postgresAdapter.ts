import crypto from 'node:crypto';
import { neon, type NeonQueryFunction } from '@neondatabase/serverless';
import { config } from '../config';
import { LicenseCrypto, LicensePayload } from '../crypto/licenseCrypto';
import {
  BACKUP_FORMAT,
  BACKUP_VERSION,
  BackupPayload,
  ImportOptions,
  ImportResult,
  normalizeSqlValue
} from './dataMigration';
import {
  AUDIT_COLUMNS,
  ApproveRegistrationOptions,
  AuditLogInput,
  ChangeMachinePlanOptions,
  ClientRegistrationRecord,
  DEMO_LICENSE_KEY,
  DashboardStats,
  ILicenseDatabase,
  LICENSE_COLUMNS,
  LicenseRecord,
  MACHINE_COLUMNS,
  MachineRecord,
  REGISTRATION_COLUMNS,
  RegisterMachineInput,
  TableCounts,
  UpsertRegistrationInput,
  getDefaultFeaturesForEdition
} from './types';

type NeonFullSql = NeonQueryFunction<false, true>;

export class PostgresLicenseDatabase implements ILicenseDatabase {
  public readonly driverName = 'postgres' as const;
  private sql: NeonFullSql | null = null;
  private initPromise: Promise<void> | null = null;

  constructor(private readonly connectionString: string) {}

  private getSql(): NeonFullSql {
    if (!this.sql) {
      if (!this.connectionString) {
        throw new Error('DATABASE_URL chưa được cấu hình cho Neon Postgres.');
      }
      this.sql = neon(this.connectionString, { fullResults: true });
    }
    return this.sql;
  }

  public async ensureInitialized(): Promise<void> {
    if (!this.initPromise) {
      this.initPromise = this.initializeSchemaAndSeed().catch((err) => {
        this.initPromise = null;
        throw err;
      });
    }
    return this.initPromise;
  }

  private async initializeSchemaAndSeed(): Promise<void> {
    const sql = this.getSql();

    await sql.query(`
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
      )
    `);

    await sql.query(`
      CREATE TABLE IF NOT EXISTS machines (
        id TEXT PRIMARY KEY,
        license_id TEXT NOT NULL REFERENCES licenses(id) ON DELETE CASCADE,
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
        UNIQUE(license_id, machine_fingerprint)
      )
    `);

    await sql.query(`
      CREATE TABLE IF NOT EXISTS audit_logs (
        id BIGSERIAL PRIMARY KEY,
        machine_fingerprint TEXT,
        license_key TEXT,
        action TEXT NOT NULL,
        ip_address TEXT,
        details TEXT,
        created_at TEXT NOT NULL
      )
    `);

    await sql.query(`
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
        assigned_license_id TEXT REFERENCES licenses(id) ON DELETE SET NULL,
        signed_package TEXT,
        registered_at TEXT NOT NULL,
        last_seen_at TEXT NOT NULL,
        approved_at TEXT,
        notes TEXT
      )
    `);

    await sql.query('CREATE INDEX IF NOT EXISTS idx_machines_fingerprint ON machines(machine_fingerprint)');
    await sql.query('CREATE INDEX IF NOT EXISTS idx_machines_license_id ON machines(license_id)');
    await sql.query('CREATE INDEX IF NOT EXISTS idx_audit_logs_created_at ON audit_logs(created_at)');

    const countRes = await sql.query('SELECT COUNT(*)::int AS count FROM licenses');
    const count = Number((countRes.rows[0] as any)?.count ?? 0);
    if (count === 0) {
      console.log('Seeding initial demo Enterprise license in Neon Postgres...');
      const features = getDefaultFeaturesForEdition('Enterprise');
      await this.insertLicenseRecord({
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
    }
  }

  private async insertLicenseRecord(license: Omit<LicenseRecord, 'id'>): Promise<LicenseRecord> {
    const id = crypto.randomUUID();
    await this.getSql().query(
      `INSERT INTO licenses (
        id, license_key, customer_name, edition, license_type,
        max_machines, allowed_features, max_cameras, issued_at,
        expires_at, status, notes
      ) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12)`,
      [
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
      ]
    );
    return { id, ...license };
  }

  // --- LICENSES ---

  public async createLicense(license: Omit<LicenseRecord, 'id'>): Promise<LicenseRecord> {
    await this.ensureInitialized();
    return this.insertLicenseRecord(license);
  }

  public async getLicenseByKey(licenseKey: string): Promise<LicenseRecord | undefined> {
    await this.ensureInitialized();
    const res = await this.getSql().query(
      'SELECT * FROM licenses WHERE license_key = $1',
      [licenseKey]
    );
    return res.rows[0] as LicenseRecord | undefined;
  }

  public async getLicenseById(id: string): Promise<LicenseRecord | undefined> {
    await this.ensureInitialized();
    const res = await this.getSql().query(
      'SELECT * FROM licenses WHERE id = $1',
      [id]
    );
    return res.rows[0] as LicenseRecord | undefined;
  }

  public async listLicenses(): Promise<LicenseRecord[]> {
    await this.ensureInitialized();
    const res = await this.getSql().query('SELECT * FROM licenses ORDER BY issued_at DESC');
    return res.rows as LicenseRecord[];
  }

  public async updateLicenseStatus(licenseId: string, status: string): Promise<void> {
    await this.ensureInitialized();
    await this.getSql().query(
      'UPDATE licenses SET status = $1 WHERE id = $2',
      [status, licenseId]
    );
  }

  public async deleteLicense(licenseId: string): Promise<boolean> {
    await this.ensureInitialized();
    const sql = this.getSql();
    const license = await this.getLicenseById(licenseId);
    if (!license) return false;

    const now = new Date().toISOString();
    await sql.query(
      `UPDATE machines SET
        is_revoked = 1,
        revoked_reason = 'License đã bị Quản trị viên xóa hoàn toàn',
        revoked_at = $1
      WHERE license_id = $2`,
      [now, licenseId]
    );

    await sql.query(
      'DELETE FROM client_registrations WHERE assigned_license_id = $1',
      [licenseId]
    );

    const res = await sql.query('DELETE FROM licenses WHERE id = $1', [licenseId]);

    await this.logAudit({
      license_key: license.license_key,
      action: 'ADMIN_DELETE_LICENSE',
      details: { customerName: license.customer_name, edition: license.edition }
    });

    return Number(res.rowCount ?? 0) > 0;
  }

  // --- MACHINES ---

  public async getMachine(licenseId: string, machineFingerprint: string): Promise<MachineRecord | undefined> {
    await this.ensureInitialized();
    const res = await this.getSql().query(
      'SELECT * FROM machines WHERE license_id = $1 AND machine_fingerprint = $2',
      [licenseId, machineFingerprint]
    );
    return res.rows[0] as MachineRecord | undefined;
  }

  public async getMachineByFingerprint(machineFingerprint: string): Promise<MachineRecord | undefined> {
    await this.ensureInitialized();
    const res = await this.getSql().query(
      `SELECT m.*, l.customer_name, l.license_key, l.edition
      FROM machines m
      JOIN licenses l ON m.license_id = l.id
      WHERE m.machine_fingerprint = $1
      LIMIT 1`,
      [machineFingerprint]
    );
    return res.rows[0] as MachineRecord | undefined;
  }

  public async countActiveMachinesForLicense(licenseId: string): Promise<number> {
    await this.ensureInitialized();
    const res = await this.getSql().query(
      'SELECT COUNT(*)::int AS count FROM machines WHERE license_id = $1 AND is_revoked = 0',
      [licenseId]
    );
    return Number((res.rows[0] as any)?.count ?? 0);
  }

  public async registerOrUpdateMachine(data: RegisterMachineInput): Promise<MachineRecord> {
    await this.ensureInitialized();
    const sql = this.getSql();
    const existing = await this.getMachine(data.license_id, data.machine_fingerprint);
    const now = new Date().toISOString();

    if (existing) {
      await sql.query(
        `UPDATE machines SET
          machine_name = $1,
          os_version = $2,
          app_version = $3,
          local_ip = $4,
          public_ip = $5,
          last_heartbeat = $6
        WHERE id = $7`,
        [
          data.machine_name,
          data.os_version,
          data.app_version,
          data.local_ip,
          data.public_ip,
          now,
          existing.id
        ]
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
    await sql.query(
      `INSERT INTO machines (
        id, license_id, machine_fingerprint, machine_name,
        os_version, app_version, local_ip, public_ip,
        activated_at, last_heartbeat, is_revoked, is_suspended
      ) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, 0, 0)`,
      [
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
      ]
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
    const sql = this.getSql();
    const now = new Date().toISOString();
    const machine = await this.getMachineByFingerprint(machineFingerprint);
    if (!machine) return undefined;

    if (appVersion) {
      await sql.query(
        'UPDATE machines SET last_heartbeat = $1, public_ip = $2, app_version = $3 WHERE id = $4',
        [now, publicIp, appVersion, machine.id]
      );
    } else {
      await sql.query(
        'UPDATE machines SET last_heartbeat = $1, public_ip = $2 WHERE id = $3',
        [now, publicIp, machine.id]
      );
    }

    return { ...machine, last_heartbeat: now, public_ip: publicIp };
  }

  public async setMachineRevoked(
    machineFingerprint: string,
    revoked: boolean,
    reason?: string
  ): Promise<boolean> {
    await this.ensureInitialized();
    const sql = this.getSql();
    const now = new Date().toISOString();
    const res = await sql.query(
      `UPDATE machines SET
        is_revoked = $1,
        revoked_reason = $2,
        revoked_at = $3
      WHERE machine_fingerprint = $4`,
      [revoked ? 1 : 0, reason || null, revoked ? now : null, machineFingerprint]
    );

    if (revoked) {
      await sql.query(
        `UPDATE client_registrations SET
          status = 'Rejected',
          notes = $1,
          signed_package = NULL
        WHERE machine_fingerprint = $2`,
        [reason || 'Thu hồi bởi Quản trị viên', machineFingerprint]
      );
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
          await sql.query(
            `UPDATE client_registrations SET
              status = 'Approved',
              notes = 'Đã khôi phục bản quyền',
              signed_package = $1
            WHERE machine_fingerprint = $2`,
            [JSON.stringify(signedPackage), machineFingerprint]
          );
        }
      }
    }

    return Number(res.rowCount ?? 0) > 0;
  }

  public async setMachineSuspended(machineFingerprint: string, suspended: boolean): Promise<boolean> {
    await this.ensureInitialized();
    const res = await this.getSql().query(
      'UPDATE machines SET is_suspended = $1 WHERE machine_fingerprint = $2',
      [suspended ? 1 : 0, machineFingerprint]
    );
    return Number(res.rowCount ?? 0) > 0;
  }

  public async deleteMachine(machineFingerprint: string): Promise<boolean> {
    await this.ensureInitialized();
    const sql = this.getSql();
    const res = await sql.query(
      'DELETE FROM machines WHERE machine_fingerprint = $1',
      [machineFingerprint]
    );
    await sql.query(
      'DELETE FROM client_registrations WHERE machine_fingerprint = $1',
      [machineFingerprint]
    );
    return Number(res.rowCount ?? 0) > 0;
  }

  public async changeMachinePlan(
    machineFingerprint: string,
    options: ChangeMachinePlanOptions
  ): Promise<{ success: boolean; message: string; package?: any }> {
    await this.ensureInitialized();
    const sql = this.getSql();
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

    await sql.query(
      `UPDATE licenses SET
        edition = $1,
        license_type = $2,
        expires_at = $3,
        allowed_features = $4
      WHERE id = $5`,
      [edition, licenseType, newExpiresAt, JSON.stringify(features), currentLicense.id]
    );

    await sql.query(
      `UPDATE machines SET
        is_revoked = 0,
        revoked_reason = NULL,
        revoked_at = NULL,
        is_suspended = 0
      WHERE machine_fingerprint = $1`,
      [machineFingerprint]
    );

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

    await sql.query(
      `UPDATE client_registrations SET
        status = 'Approved',
        signed_package = $1,
        notes = $2
      WHERE machine_fingerprint = $3`,
      [
        JSON.stringify(signedPackage),
        `Đã chuyển sang gói ${edition} (${licenseType})`,
        machineFingerprint
      ]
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
    const res = await this.getSql().query(`
      SELECT m.*, l.customer_name, l.license_key, l.edition, l.status AS license_status
      FROM machines m
      JOIN licenses l ON m.license_id = l.id
      ORDER BY m.last_heartbeat DESC
    `);
    return res.rows as MachineRecord[];
  }

  // --- AUDIT LOGS & STATS ---

  public async logAudit(entry: AuditLogInput): Promise<void> {
    await this.ensureInitialized();
    const now = new Date().toISOString();
    const detailsJson = entry.details ? JSON.stringify(entry.details) : null;

    await this.getSql().query(
      `INSERT INTO audit_logs (machine_fingerprint, license_key, action, ip_address, details, created_at)
      VALUES ($1, $2, $3, $4, $5, $6)`,
      [
        entry.machine_fingerprint || null,
        entry.license_key || null,
        entry.action,
        entry.ip_address || null,
        detailsJson,
        now
      ]
    );
  }

  public async getDashboardStats(): Promise<DashboardStats> {
    await this.ensureInitialized();
    const sql = this.getSql();
    const twelveHoursAgo = new Date(Date.now() - 12 * 3600 * 1000).toISOString();

    const [licRes, machRes, revRes, pendRes, onlineRes] = await Promise.all([
      sql.query('SELECT COUNT(*)::int AS c FROM licenses'),
      sql.query('SELECT COUNT(*)::int AS c FROM machines'),
      sql.query('SELECT COUNT(*)::int AS c FROM machines WHERE is_revoked = 1'),
      sql.query("SELECT COUNT(*)::int AS c FROM client_registrations WHERE status = 'Pending'"),
      sql.query(
        'SELECT COUNT(*)::int AS c FROM machines WHERE is_revoked = 0 AND is_suspended = 0 AND last_heartbeat >= $1',
        [twelveHoursAgo]
      )
    ]);

    return {
      totalLicenses: Number((licRes.rows[0] as any)?.c ?? 0),
      totalMachines: Number((machRes.rows[0] as any)?.c ?? 0),
      activeOnlineMachines: Number((onlineRes.rows[0] as any)?.c ?? 0),
      revokedMachines: Number((revRes.rows[0] as any)?.c ?? 0),
      pendingRegistrations: Number((pendRes.rows[0] as any)?.c ?? 0)
    };
  }

  // --- BACKUP / MIGRATION ---

  public async exportAllData(): Promise<BackupPayload> {
    await this.ensureInitialized();
    const sql = this.getSql();

    const [licRes, machRes, regRes, auditRes] = await Promise.all([
      sql.query(`SELECT ${LICENSE_COLUMNS.join(', ')} FROM licenses ORDER BY issued_at ASC`),
      sql.query(`SELECT ${MACHINE_COLUMNS.join(', ')} FROM machines`),
      sql.query(`SELECT ${REGISTRATION_COLUMNS.join(', ')} FROM client_registrations`),
      sql.query(`SELECT ${AUDIT_COLUMNS.join(', ')} FROM audit_logs ORDER BY id ASC`)
    ]);

    return {
      meta: {
        format: BACKUP_FORMAT,
        version: BACKUP_VERSION,
        exportedAt: new Date().toISOString(),
        counts: {
          licenses: licRes.rows.length,
          machines: machRes.rows.length,
          clientRegistrations: regRes.rows.length,
          auditLogs: auditRes.rows.length
        }
      },
      licenses: licRes.rows,
      machines: machRes.rows,
      clientRegistrations: regRes.rows,
      auditLogs: auditRes.rows,
      keys: null
    };
  }

  public async importAllData(payload: BackupPayload, options: ImportOptions = {}): Promise<ImportResult> {
    await this.ensureInitialized();
    const sql = this.getSql();
    const replace = options.replace !== false;

    const licenses = Array.isArray(payload?.licenses)
      ? payload.licenses.filter((r) => r && typeof r === 'object')
      : [];
    const machines = Array.isArray(payload?.machines)
      ? payload.machines.filter((r) => r && typeof r === 'object')
      : [];
    const registrations = Array.isArray(payload?.clientRegistrations)
      ? payload.clientRegistrations.filter((r) => r && typeof r === 'object')
      : [];
    const auditLogs = Array.isArray(payload?.auditLogs)
      ? payload.auditLogs.filter((r) => r && typeof r === 'object')
      : [];

    const buildInsertSql = (
      table: string,
      columns: readonly string[],
      conflictTarget: string | null
    ): string => {
      const placeholders = columns.map((_, idx) => `$${idx + 1}`).join(', ');
      if (!replace && conflictTarget) {
        return `INSERT INTO ${table} (${columns.join(', ')}) VALUES (${placeholders}) ON CONFLICT (${conflictTarget}) DO NOTHING`;
      }
      if (!replace && !conflictTarget) {
        return `INSERT INTO ${table} (${columns.join(', ')}) VALUES (${placeholders}) ON CONFLICT DO NOTHING`;
      }
      if (conflictTarget) {
        const updates = columns
          .filter((col) => col !== conflictTarget)
          .map((col) => `${col} = EXCLUDED.${col}`)
          .join(', ');
        return `INSERT INTO ${table} (${columns.join(', ')}) VALUES (${placeholders}) ON CONFLICT (${conflictTarget}) DO UPDATE SET ${updates}`;
      }
      return `INSERT INTO ${table} (${columns.join(', ')}) VALUES (${placeholders})`;
    };

    const licSql = buildInsertSql('licenses', LICENSE_COLUMNS, 'id');
    const regSql = buildInsertSql('client_registrations', REGISTRATION_COLUMNS, 'id');
    const machSql = buildInsertSql('machines', MACHINE_COLUMNS, 'id');
    const auditSql = buildInsertSql('audit_logs', AUDIT_COLUMNS, null);

    await sql.transaction((txn) => {
      const queries = [];

      if (replace) {
        queries.push(txn.query('DELETE FROM audit_logs'));
        queries.push(txn.query('DELETE FROM machines'));
        queries.push(txn.query('DELETE FROM client_registrations'));
        queries.push(txn.query('DELETE FROM licenses'));
      }

      for (const row of licenses) {
        queries.push(txn.query(licSql, LICENSE_COLUMNS.map((col) => normalizeSqlValue(row[col]))));
      }
      for (const row of registrations) {
        queries.push(txn.query(regSql, REGISTRATION_COLUMNS.map((col) => normalizeSqlValue(row[col]))));
      }
      for (const row of machines) {
        queries.push(txn.query(machSql, MACHINE_COLUMNS.map((col) => normalizeSqlValue(row[col]))));
      }
      if (replace) {
        for (const row of auditLogs) {
          queries.push(txn.query(auditSql, AUDIT_COLUMNS.map((col) => normalizeSqlValue(row[col]))));
        }
      }

      return queries;
    });

    return {
      replaced: replace,
      imported: {
        licenses: licenses.length,
        machines: machines.length,
        clientRegistrations: registrations.length,
        auditLogs: replace ? auditLogs.length : 0
      }
    };
  }

  public async getTableCounts(): Promise<TableCounts> {
    await this.ensureInitialized();
    const sql = this.getSql();
    const [licRes, machRes, regRes, auditRes] = await Promise.all([
      sql.query('SELECT COUNT(*)::int AS c FROM licenses'),
      sql.query('SELECT COUNT(*)::int AS c FROM machines'),
      sql.query('SELECT COUNT(*)::int AS c FROM client_registrations'),
      sql.query('SELECT COUNT(*)::int AS c FROM audit_logs')
    ]);

    return {
      licenses: Number((licRes.rows[0] as any)?.c ?? 0),
      machines: Number((machRes.rows[0] as any)?.c ?? 0),
      clientRegistrations: Number((regRes.rows[0] as any)?.c ?? 0),
      auditLogs: Number((auditRes.rows[0] as any)?.c ?? 0)
    };
  }

  // --- CLIENT REGISTRATION & 1-CLICK APPROVAL ---

  public async upsertClientRegistration(
    data: UpsertRegistrationInput
  ): Promise<{ registration: ClientRegistrationRecord; isNew: boolean }> {
    await this.ensureInitialized();
    const sql = this.getSql();
    const existingRes = await sql.query(
      'SELECT * FROM client_registrations WHERE machine_fingerprint = $1',
      [data.machine_fingerprint]
    );
    const existing = existingRes.rows[0] as ClientRegistrationRecord | undefined;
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

      await sql.query(
        `UPDATE client_registrations
        SET machine_name = $1, os_version = $2, app_version = $3, local_ip = $4, public_ip = $5,
            status = $6, signed_package = $7, assigned_license_id = $8, notes = $9, last_seen_at = $10
        WHERE id = $11`,
        [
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
        ]
      );

      const updatedRes = await sql.query(
        `SELECT r.*, l.customer_name, l.license_key, l.edition
        FROM client_registrations r
        LEFT JOIN licenses l ON r.assigned_license_id = l.id
        WHERE r.id = $1`,
        [existing.id]
      );

      return { registration: updatedRes.rows[0] as ClientRegistrationRecord, isNew: false };
    }

    const id = crypto.randomUUID();
    await sql.query(
      `INSERT INTO client_registrations (
        id, machine_fingerprint, formatted_machine_code, machine_name,
        os_version, app_version, local_ip, public_ip, status,
        registered_at, last_seen_at
      ) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, 'Pending', $9, $10)`,
      [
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
      ]
    );

    const createdRes = await sql.query(
      'SELECT * FROM client_registrations WHERE id = $1',
      [id]
    );

    await this.logAudit({
      machine_fingerprint: data.machine_fingerprint,
      action: 'CLIENT_AUTO_REGISTERED',
      ip_address: data.public_ip || data.local_ip,
      details: { machine_name: data.machine_name, formatted_code: data.formatted_machine_code }
    });

    return { registration: createdRes.rows[0] as ClientRegistrationRecord, isNew: true };
  }

  public async getRegistrationByFingerprint(fingerprint: string): Promise<ClientRegistrationRecord | null> {
    await this.ensureInitialized();
    const res = await this.getSql().query(
      `SELECT r.*, l.customer_name, l.license_key, l.edition
      FROM client_registrations r
      LEFT JOIN licenses l ON r.assigned_license_id = l.id
      WHERE r.machine_fingerprint = $1`,
      [fingerprint]
    );
    return (res.rows[0] as ClientRegistrationRecord | undefined) || null;
  }

  public async listPendingRegistrations(): Promise<ClientRegistrationRecord[]> {
    await this.ensureInitialized();
    const res = await this.getSql().query(
      "SELECT * FROM client_registrations WHERE status = 'Pending' ORDER BY last_seen_at DESC"
    );
    return res.rows as ClientRegistrationRecord[];
  }

  public async getClientRegistrationByFingerprint(fingerprint: string): Promise<ClientRegistrationRecord | undefined> {
    await this.ensureInitialized();
    const res = await this.getSql().query(
      'SELECT * FROM client_registrations WHERE machine_fingerprint = $1',
      [fingerprint]
    );
    return res.rows[0] as ClientRegistrationRecord | undefined;
  }

  public async approveClientRegistration(
    registrationId: string,
    options: ApproveRegistrationOptions
  ): Promise<{ success: boolean; package?: any; message?: string }> {
    await this.ensureInitialized();
    const sql = this.getSql();
    const regRes = await sql.query(
      'SELECT * FROM client_registrations WHERE id = $1',
      [registrationId]
    );
    const reg = regRes.rows[0] as ClientRegistrationRecord | undefined;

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

    await sql.query(
      `UPDATE client_registrations
      SET status = 'Approved', assigned_license_id = $1, signed_package = $2, approved_at = $3
      WHERE id = $4`,
      [license.id, packageJson, nowIso, reg.id]
    );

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
    const sql = this.getSql();
    const regRes = await sql.query(
      'SELECT * FROM client_registrations WHERE id = $1',
      [registrationId]
    );
    const reg = regRes.rows[0] as ClientRegistrationRecord | undefined;

    if (!reg) return false;

    await sql.query(
      "UPDATE client_registrations SET status = 'Rejected', notes = $1 WHERE id = $2",
      [reason || 'Bị từ chối bởi Quản trị viên', registrationId]
    );

    await this.logAudit({
      machine_fingerprint: reg.machine_fingerprint,
      action: 'REGISTRATION_REJECTED',
      details: { reason }
    });

    return true;
  }

  public async resetClientRegistration(machineFingerprint: string): Promise<boolean> {
    await this.ensureInitialized();
    const res = await this.getSql().query(
      'DELETE FROM client_registrations WHERE machine_fingerprint = $1',
      [machineFingerprint]
    );
    return Number(res.rowCount ?? 0) > 0;
  }
}
