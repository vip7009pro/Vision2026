import { Request, Response } from 'express';
import jwt from 'jsonwebtoken';
import { DatabaseManager, getDefaultFeaturesForEdition } from '../database';
import { BackupPayload } from '../database/dataMigration';
import { LicenseCrypto } from '../crypto/licenseCrypto';
import { config } from '../config';

export class AdminController {
  /**
   * POST /api/v1/admin/login
   */
  public static async login(req: Request, res: Response): Promise<void> {
    const { username, password } = req.body;

    if (username === config.admin.username && password === config.admin.password) {
      const token = jwt.sign(
        { username, role: 'admin' },
        config.admin.jwtSecret,
        { expiresIn: '7d' }
      );

      res.json({
        success: true,
        message: 'Đăng nhập thành công!',
        token,
        username
      });
    } else {
      res.status(401).json({
        success: false,
        message: 'Tên đăng nhập hoặc mật khẩu quản trị không đúng.'
      });
    }
  }

  /**
   * GET /api/v1/admin/dashboard
   */
  public static async getDashboard(req: Request, res: Response): Promise<void> {
    const db = await DatabaseManager.getReadyInstance(config.dbPath);
    const stats = await db.getDashboardStats();
    res.json({ success: true, stats });
  }

  /**
   * GET /api/v1/admin/clients
   */
  public static async listClients(req: Request, res: Response): Promise<void> {
    const db = await DatabaseManager.getReadyInstance(config.dbPath);
    const machines = await db.listAllMachines();
    res.json({ success: true, clients: machines });
  }

  /**
   * POST /api/v1/admin/machine/revoke
   * Thu hồi bản quyền từ xa
   */
  public static async revokeMachine(req: Request, res: Response): Promise<void> {
    const db = await DatabaseManager.getReadyInstance(config.dbPath);
    const { machineFingerprint, reason } = req.body;

    if (!machineFingerprint) {
      res.status(400).json({ success: false, message: 'Thiếu machineFingerprint.' });
      return;
    }

    const ok = await db.setMachineRevoked(machineFingerprint, true, reason || 'Thu hồi bởi Quản trị viên');
    if (ok) {
      await db.logAudit({
        machine_fingerprint: machineFingerprint,
        action: 'ADMIN_REVOKE_MACHINE',
        details: { reason }
      });
      res.json({ success: true, message: 'Đã thu hồi bản quyền máy trạm thành công!' });
    } else {
      res.status(404).json({ success: false, message: 'Không tìm thấy máy trạm tương ứng.' });
    }
  }

  /**
   * POST /api/v1/admin/machine/suspend
   * Tạm khóa máy trạm
   */
  public static async suspendMachine(req: Request, res: Response): Promise<void> {
    const db = await DatabaseManager.getReadyInstance(config.dbPath);
    const { machineFingerprint, suspend } = req.body;

    const ok = await db.setMachineSuspended(machineFingerprint, suspend !== false);
    if (ok) {
      res.json({ success: true, message: `Đã ${suspend !== false ? 'tạm khóa' : 'mở khóa'} máy trạm thành công!` });
    } else {
      res.status(404).json({ success: false, message: 'Không tìm thấy máy trạm.' });
    }
  }

  /**
   * POST /api/v1/admin/machine/activate
   * Bỏ thu hồi / Kích hoạt lại máy trạm
   */
  public static async activateMachine(req: Request, res: Response): Promise<void> {
    const db = await DatabaseManager.getReadyInstance(config.dbPath);
    const { machineFingerprint } = req.body;

    const ok = await db.setMachineRevoked(machineFingerprint, false);
    if (ok) {
      await db.setMachineSuspended(machineFingerprint, false);
      res.json({ success: true, message: 'Đã khôi phục trạng thái hoạt động cho máy trạm!' });
    } else {
      res.status(404).json({ success: false, message: 'Không tìm thấy máy trạm.' });
    }
  }

  /**
   * POST /api/v1/admin/machine/transfer
   * Hủy liên kết máy cũ để cho phép chuyển sang máy mới
   */
  public static async transferMachine(req: Request, res: Response): Promise<void> {
    const db = await DatabaseManager.getReadyInstance(config.dbPath);
    const { machineFingerprint } = req.body;

    const ok = await db.deleteMachine(machineFingerprint);
    if (ok) {
      await db.logAudit({
        machine_fingerprint: machineFingerprint,
        action: 'ADMIN_TRANSFER_DELETED_OLD_MACHINE'
      });
      res.json({ success: true, message: 'Đã hủy liên kết máy cũ. Khách hàng có thể kích hoạt máy tính mới ngay.' });
    } else {
      res.status(404).json({ success: false, message: 'Không tìm thấy máy trạm.' });
    }
  }

  /**
   * GET /api/v1/admin/licenses
   */
  public static async listLicenses(req: Request, res: Response): Promise<void> {
    const db = await DatabaseManager.getReadyInstance(config.dbPath);
    const licenses = await db.listLicenses();
    res.json({ success: true, licenses });
  }

  /**
   * POST /api/v1/admin/license/create
   * Tạo License Key mới
   */
  public static async createLicense(req: Request, res: Response): Promise<void> {
    const db = await DatabaseManager.getReadyInstance(config.dbPath);
    const {
      customerName,
      edition,
      licenseType,
      maxMachines,
      expiresAt,
      allowedFeatures,
      maxCameras,
      customKey,
      notes
    } = req.body;

    if (!customerName) {
      res.status(400).json({ success: false, message: 'Tên khách hàng không được để trống.' });
      return;
    }

    const finalEdition = edition || 'Enterprise';
    const key = (customKey && customKey.trim().length > 5)
      ? customKey.trim().toUpperCase()
      : LicenseCrypto.generateLicenseKey(finalEdition.substring(0, 3));

    const defaultFeatures = getDefaultFeaturesForEdition('Enterprise');

    const license = await db.createLicense({
      license_key: key,
      customer_name: customerName.trim(),
      edition: finalEdition,
      license_type: licenseType || 'Perpetual',
      max_machines: parseInt(maxMachines || '1', 10),
      allowed_features: JSON.stringify(allowedFeatures || defaultFeatures),
      max_cameras: parseInt(maxCameras || '4', 10),
      issued_at: new Date().toISOString(),
      expires_at: expiresAt || null,
      status: 'Active',
      notes: notes || null
    });

    await db.logAudit({
      license_key: key,
      action: 'ADMIN_CREATE_LICENSE',
      details: { customerName, edition: finalEdition }
    });

    res.json({
      success: true,
      message: 'Tạo mã License Key mới thành công!',
      license
    });
  }

  /**
   * GET /api/v1/admin/pending-registrations
   */
  public static async listPendingRegistrations(req: Request, res: Response): Promise<void> {
    const db = await DatabaseManager.getReadyInstance(config.dbPath);
    const rawList = await db.listPendingRegistrations();
    const pending = rawList.map(r => ({
      ...r,
      fingerprint: r.machine_fingerprint,
      formattedCode: r.formatted_machine_code,
      machineName: r.machine_name,
      osVersion: r.os_version,
      appVersion: r.app_version,
      ipAddress: r.local_ip || r.public_ip,
      updatedAt: r.last_seen_at
    }));
    res.json({ success: true, pending, registrations: pending, count: pending.length });
  }

  /**
   * POST /api/v1/admin/registration/approve
   * 1-Click Approve hoặc Custom Approve
   */
  public static async approveRegistration(req: Request, res: Response): Promise<void> {
    const db = await DatabaseManager.getReadyInstance(config.dbPath);
    const {
      registrationId,
      licenseId,
      customerName,
      edition,
      licenseType,
      expirationDays,
      maxCameras,
      allowedFeatures,
      notes
    } = req.body;

    if (!registrationId) {
      res.status(400).json({ success: false, message: 'Thiếu registrationId.' });
      return;
    }

    const expDays = expirationDays !== undefined ? expirationDays : req.body.durationDays;
    const result = await db.approveClientRegistration(registrationId, {
      license_id: licenseId,
      customer_name: customerName,
      edition: edition || 'Enterprise',
      license_type: licenseType || (expDays && parseInt(expDays, 10) > 0 ? 'Trial' : 'Perpetual'),
      expiration_days: expDays !== undefined ? parseInt(expDays, 10) : undefined,
      max_cameras: maxCameras ? parseInt(maxCameras, 10) : 4,
      allowed_features: allowedFeatures,
      notes
    });

    if (result.success) {
      res.json(result);
    } else {
      res.status(400).json(result);
    }
  }

  /**
   * POST /api/v1/admin/machine/delete
   * Xóa hoàn toàn máy trạm khỏi hệ thống
   */
  public static async deleteMachine(req: Request, res: Response): Promise<void> {
    const db = await DatabaseManager.getReadyInstance(config.dbPath);
    const { machineFingerprint } = req.body;
    if (!machineFingerprint) {
      res.status(400).json({ success: false, message: 'Thiếu machineFingerprint.' });
      return;
    }
    const success = await db.deleteMachine(machineFingerprint);
    res.json({ success, message: success ? 'Đã xóa hoàn toàn máy trạm khỏi hệ thống.' : 'Không tìm thấy máy trạm.' });
  }

  /**
   * POST /api/v1/admin/registration/reject
   */
  public static async rejectRegistration(req: Request, res: Response): Promise<void> {
    const db = await DatabaseManager.getReadyInstance(config.dbPath);
    const { registrationId, reason } = req.body;

    if (!registrationId) {
      res.status(400).json({ success: false, message: 'Thiếu registrationId.' });
      return;
    }

    const ok = await db.rejectClientRegistration(registrationId, reason);
    if (ok) {
      res.json({ success: true, message: 'Đã từ chối yêu cầu cấp phép cho máy trạm này.' });
    } else {
      res.status(404).json({ success: false, message: 'Không tìm thấy yêu cầu đăng ký.' });
    }
  }

  /**
   * POST /api/v1/admin/license/delete
   * Xóa vĩnh viễn một License và thu hồi toàn bộ máy trạm đang dùng
   */
  public static async deleteLicense(req: Request, res: Response): Promise<void> {
    const db = await DatabaseManager.getReadyInstance(config.dbPath);
    const { licenseId } = req.body;

    if (!licenseId) {
      res.status(400).json({ success: false, message: 'Thiếu licenseId.' });
      return;
    }

    const ok = await db.deleteLicense(licenseId);
    if (ok) {
      res.json({ success: true, message: 'Đã xóa vĩnh viễn License Key và thu hồi toàn bộ máy trạm liên kết thành công!' });
    } else {
      res.status(404).json({ success: false, message: 'Không tìm thấy License Key cần xóa.' });
    }
  }

  /**
   * POST /api/v1/admin/machine/change-plan
   * Thay đổi gói cước (Basic/Pro/Enterprise) hoặc thời hạn (Vĩnh viễn/1 năm/Dùng thử) cho máy trạm cụ thể
   */
  public static async changeMachinePlan(req: Request, res: Response): Promise<void> {
    const db = await DatabaseManager.getReadyInstance(config.dbPath);
    const { machineFingerprint, edition, licenseType, durationDays } = req.body;

    if (!machineFingerprint) {
      res.status(400).json({ success: false, message: 'Thiếu machineFingerprint.' });
      return;
    }

    const result = await db.changeMachinePlan(machineFingerprint, {
      edition: edition || 'Enterprise',
      licenseType: licenseType || 'Perpetual',
      durationDays: durationDays !== undefined ? parseInt(durationDays, 10) : 0
    });

    if (result.success) {
      res.json(result);
    } else {
      res.status(400).json(result);
    }
  }

  /**
   * POST /api/v1/admin/registration/reset
   */
  public static async resetRegistration(req: Request, res: Response): Promise<void> {
    const db = await DatabaseManager.getReadyInstance(config.dbPath);
    const { machineFingerprint } = req.body;
    if (!machineFingerprint) {
      res.status(400).json({ success: false, message: 'Thiếu machineFingerprint.' });
      return;
    }
    await db.resetClientRegistration(machineFingerprint);
    res.json({ success: true, message: 'Đã xóa đăng ký cũ của máy trạm để test đăng ký mới.' });
  }

  /**
   * GET /api/v1/admin/data/export
   * Xuất toàn bộ dữ liệu (CSDL + cặp khóa RSA) để sao lưu hoặc di trú sang máy chủ mới.
   */
  public static async exportData(req: Request, res: Response): Promise<void> {
    const db = await DatabaseManager.getReadyInstance(config.dbPath);
    const backup = await db.exportAllData();

    try {
      backup.keys = LicenseCrypto.exportKeyPair(config.keysDir);
    } catch {
      backup.keys = null;
    }

    if (backup.meta) {
      backup.meta.source = req.headers.host || '';
    }

    await db.logAudit({
      action: 'ADMIN_EXPORT_DATA',
      ip_address: req.ip,
      details: backup.meta?.counts
    });

    res.json({
      success: true,
      message: 'Xuất toàn bộ dữ liệu thành công!',
      backup
    });
  }

  /**
   * POST /api/v1/admin/data/import
   * Phục hồi toàn bộ dữ liệu từ file sao lưu (mặc định ghi đè toàn bộ).
   */
  public static async importData(req: Request, res: Response): Promise<void> {
    const db = await DatabaseManager.getReadyInstance(config.dbPath);
    const backup: BackupPayload | undefined = req.body?.backup || req.body?.data || req.body;
    const replace = req.body?.replace !== false;
    const restoreKeys = req.body?.restoreKeys !== false;

    if (!backup || (!Array.isArray(backup.licenses) && !Array.isArray(backup.machines))) {
      res.status(400).json({
        success: false,
        message: 'File sao lưu không hợp lệ hoặc thiếu dữ liệu licenses/machines.'
      });
      return;
    }

    const before = await db.getTableCounts();

    let result;
    try {
      result = await db.importAllData(backup, { replace });
    } catch (err: any) {
      res.status(400).json({ success: false, message: `Phục hồi dữ liệu thất bại: ${err.message}` });
      return;
    }

    let keysRestored = false;
    let keysWarning: string | null = null;
    if (restoreKeys && backup.keys && backup.keys.privateKey && backup.keys.publicKey) {
      try {
        LicenseCrypto.importKeyPair(config.keysDir, backup.keys.privateKey, backup.keys.publicKey);
        keysRestored = true;
      } catch (err: any) {
        keysWarning = `Không thể phục hồi khóa RSA: ${err.message}`;
      }
    }

    const after = await db.getTableCounts();

    await db.logAudit({
      action: 'ADMIN_IMPORT_DATA',
      ip_address: req.ip,
      details: { replace, ...result.imported, keysRestored }
    });

    res.json({
      success: true,
      message: replace
        ? 'Đã phục hồi (ghi đè) toàn bộ dữ liệu thành công!'
        : 'Đã nhập bổ sung dữ liệu mới thành công!',
      replaced: result.replaced,
      imported: result.imported,
      keysRestored,
      keysWarning,
      needsRestart: keysRestored,
      before,
      after
    });
  }
}
