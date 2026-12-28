import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';

export interface LicensePayload {
  licenseId: string;
  licenseKey: string;
  customerName: string;
  edition: 'Basic' | 'Pro' | 'Enterprise';
  machineFingerprint: string;
  machineName: string;
  licenseType: 'Perpetual' | 'Subscription' | 'Trial';
  issuedDateUtc: string;
  expirationDateUtc: string | null;
  allowedFeatures: string[];
  maxCameraCount: number;
  heartbeatIntervalHours: number;
  gracePeriodDays: number;
}

export interface SignedLicensePackage {
  payload: LicensePayload;
  signature: string; // Base64
}

export interface OfflineRequestPayload {
  machineFingerprint: string;
  machineName: string;
  osVersion: string;
  requestTimestampUtc: string;
  appVersion: string;
}

function isVercelRuntime(): boolean {
  return process.env.VERCEL === '1' || Boolean(process.env.VERCEL);
}

/**
 * Chuẩn hóa chuỗi khóa PEM đọc từ biến môi trường:
 * - Hỗ trợ PEM multiline nguyên bản
 * - Hỗ trợ PEM escape `\n` một dòng
 * - Hỗ trợ PEM mã hóa Base64
 */
function normalizePem(raw: string): string {
  let value = raw.trim();
  if (!value) return '';

  // Bỏ cặp dấu ngoặc kép bao ngoài nếu người dùng copy cả dấu nháy
  if ((value.startsWith('"') && value.endsWith('"')) || (value.startsWith("'") && value.endsWith("'"))) {
    value = value.slice(1, -1).trim();
  }

  if (!value.includes('-----BEGIN')) {
    try {
      const decoded = Buffer.from(value, 'base64').toString('utf8').trim();
      if (decoded.includes('-----BEGIN')) {
        value = decoded;
      }
    } catch {
      // Giữ nguyên value gốc nếu không phải Base64
    }
  }

  value = value.replace(/\\r\\n/g, '\n').replace(/\\n/g, '\n').replace(/\r\n/g, '\n');
  if (!value.endsWith('\n')) {
    value += '\n';
  }
  return value;
}

export class LicenseCrypto {
  private static privateKeyPem: string | null = null;
  private static publicKeyPem: string | null = null;
  private static loadedFromEnv = false;

  /**
   * Đảm bảo cặp khóa RSA-2048 sẵn sàng:
   * 1. Ưu tiên đọc từ biến môi trường RSA_PRIVATE_KEY & RSA_PUBLIC_KEY (Vercel Serverless)
   * 2. Nếu chạy trên Vercel mà thiếu env var -> ném lỗi rõ ràng (tuyệt đối không tự sinh khóa ngẫu nhiên)
   * 3. Local / Docker -> đọc hoặc tự sinh trong thư mục keysDir
   */
  public static ensureKeyPair(keysDir: string = './keys'): { privateKey: string; publicKey: string } {
    if (this.privateKeyPem && this.publicKeyPem) {
      return { privateKey: this.privateKeyPem, publicKey: this.publicKeyPem };
    }

    const envPrivRaw = process.env.RSA_PRIVATE_KEY || '';
    const envPubRaw = process.env.RSA_PUBLIC_KEY || '';
    const hasEnvPriv = envPrivRaw.trim().length > 0;
    const hasEnvPub = envPubRaw.trim().length > 0;

    if (hasEnvPriv && hasEnvPub) {
      const privateKey = normalizePem(envPrivRaw);
      const publicKey = normalizePem(envPubRaw);
      if (!privateKey.includes('-----BEGIN') || !publicKey.includes('-----BEGIN')) {
        throw new Error('Biến môi trường RSA_PRIVATE_KEY hoặc RSA_PUBLIC_KEY không đúng định dạng PEM/Base64.');
      }
      this.privateKeyPem = privateKey;
      this.publicKeyPem = publicKey;
      this.loadedFromEnv = true;
      return { privateKey, publicKey };
    }

    if (isVercelRuntime()) {
      throw new Error(
        'Thiếu biến môi trường RSA_PRIVATE_KEY hoặc RSA_PUBLIC_KEY trên Vercel. ' +
        'Vui lòng cấu hình đầy đủ cả hai biến môi trường trong Vercel Project Settings để giữ chữ ký số cố định.'
      );
    }

    if (!fs.existsSync(keysDir)) {
      fs.mkdirSync(keysDir, { recursive: true });
    }

    const privateKeyPath = path.join(keysDir, 'private.pem');
    const publicKeyPath = path.join(keysDir, 'public.pem');

    if (fs.existsSync(privateKeyPath) && fs.existsSync(publicKeyPath)) {
      this.privateKeyPem = fs.readFileSync(privateKeyPath, 'utf8');
      this.publicKeyPem = fs.readFileSync(publicKeyPath, 'utf8');
      this.loadedFromEnv = false;
      return { privateKey: this.privateKeyPem, publicKey: this.publicKeyPem };
    }

    console.log('Generating new RSA-2048 keypair for License Server...');
    const { privateKey, publicKey } = crypto.generateKeyPairSync('rsa', {
      modulusLength: 2048,
      publicKeyEncoding: {
        type: 'spki',
        format: 'pem'
      },
      privateKeyEncoding: {
        type: 'pkcs8',
        format: 'pem'
      }
    });

    fs.writeFileSync(privateKeyPath, privateKey, { encoding: 'utf8', mode: 0o600 });
    fs.writeFileSync(publicKeyPath, publicKey, { encoding: 'utf8', mode: 0o644 });

    this.privateKeyPem = privateKey;
    this.publicKeyPem = publicKey;
    this.loadedFromEnv = false;
    console.log('RSA-2048 keypair generated successfully.');

    return { privateKey, publicKey };
  }

  public static getPublicKey(keysDir: string = './keys'): string {
    return this.ensureKeyPair(keysDir).publicKey;
  }

  public static getPrivateKey(keysDir: string = './keys'): string {
    return this.ensureKeyPair(keysDir).privateKey;
  }

  /**
   * Xuất cặp khóa RSA hiện tại dưới dạng PEM (phục vụ sao lưu / di trú máy chủ).
   * Bắt buộc phải di trú kèm khóa, nếu không các file .lic đã cấp sẽ không còn hợp lệ.
   */
  public static exportKeyPair(keysDir: string = './keys'): { privateKey: string; publicKey: string } {
    return this.ensureKeyPair(keysDir);
  }

  /** Ghi đè cặp khóa RSA từ bản sao lưu rồi xóa cache trong RAM. */
  public static importKeyPair(keysDir: string, privateKey: string, publicKey: string): void {
    if (!privateKey || !publicKey) {
      throw new Error('Cặp khóa RSA không hợp lệ (thiếu privateKey hoặc publicKey).');
    }

    if (isVercelRuntime() || this.loadedFromEnv) {
      throw new Error(
        'Trên Vercel Serverless, cặp khóa RSA được quản lý qua Environment Variables ' +
        '(RSA_PRIVATE_KEY / RSA_PUBLIC_KEY) và không thể ghi xuống ổ đĩa. ' +
        'Hãy cập nhật biến môi trường trên Vercel Dashboard.'
      );
    }

    if (!fs.existsSync(keysDir)) {
      fs.mkdirSync(keysDir, { recursive: true });
    }

    fs.writeFileSync(path.join(keysDir, 'private.pem'), privateKey, { encoding: 'utf8', mode: 0o600 });
    fs.writeFileSync(path.join(keysDir, 'public.pem'), publicKey, { encoding: 'utf8', mode: 0o644 });
    this.resetCache();
  }

  /** Xóa cache khóa trong RAM để buộc đọc lại ở lần kế tiếp. */
  public static resetCache(): void {
    this.privateKeyPem = null;
    this.publicKeyPem = null;
    this.loadedFromEnv = false;
  }

  /**
   * Tạo chuỗi Canonical JSON (sắp xếp khóa thuộc tính theo bảng chữ cái)
   * Đảm bảo dữ liệu băm đồng nhất 100% giữa Node.js và C# .NET.
   */
  public static toCanonicalJson(obj: any): string {
    if (obj === null || typeof obj !== 'object') {
      return JSON.stringify(obj);
    }
    if (Array.isArray(obj)) {
      return '[' + obj.map(item => this.toCanonicalJson(item)).join(',') + ']';
    }
    const sortedKeys = Object.keys(obj).sort();
    const parts = sortedKeys.map(key => {
      const valStr = this.toCanonicalJson(obj[key]);
      return `"${key}":${valStr}`;
    });
    return '{' + parts.join(',') + '}';
  }

  /**
   * Ký số LicensePayload bằng RSA-2048 Private Key (SHA-256)
   */
  public static signPayload(payload: LicensePayload, keysDir: string = './keys'): SignedLicensePackage {
    const privateKey = this.getPrivateKey(keysDir);
    const canonicalJson = this.toCanonicalJson(payload);

    const sign = crypto.createSign('SHA256');
    sign.update(canonicalJson, 'utf8');
    sign.end();

    const signature = sign.sign(privateKey, 'base64');
    return {
      payload,
      signature
    };
  }

  /**
   * Xác thực chữ ký số bằng Public Key
   */
  public static verifySignature(payload: LicensePayload, signatureBase64: string, keysDir: string = './keys'): boolean {
    try {
      const publicKey = this.getPublicKey(keysDir);
      const canonicalJson = this.toCanonicalJson(payload);

      const verify = crypto.createVerify('SHA256');
      verify.update(canonicalJson, 'utf8');
      verify.end();

      return verify.verify(publicKey, signatureBase64, 'base64');
    } catch {
      return false;
    }
  }

  /**
   * Sinh mã License Key ngẫu nhiên theo định dạng chuẩn: V26-ENT-XXXX-XXXX-XXXX
   */
  public static generateLicenseKey(edition: string = 'ENT'): string {
    const chars = 'ABCDEFGHJKLMNPQRSTUVWXYZ23456789'; // Loại trừ 0, O, 1, I để tránh nhầm lẫn
    const part = (len: number) => {
      let res = '';
      const bytes = crypto.randomBytes(len);
      for (let i = 0; i < len; i++) {
        res += chars[bytes[i] % chars.length];
      }
      return res;
    };
    return `V26-${edition.toUpperCase()}-${part(4)}-${part(4)}-${part(4)}`;
  }
}
