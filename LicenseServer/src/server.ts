import express, { Request, Response, NextFunction } from 'express';
import cors from 'cors';
import path from 'node:path';
import fs from 'node:fs';
import { config } from './config';
import { LicenseCrypto } from './crypto/licenseCrypto';
import { DatabaseManager } from './database';
import licenseRoutes from './routes/licenseRoutes';
import adminRoutes from './routes/adminRoutes';

const app = express();

// Middleware
app.use(cors());
// Giới hạn lớn (50MB) để hỗ trợ nhập file sao lưu toàn bộ dữ liệu tại local/VPS
// (Lưu ý: Vercel Serverless giới hạn request body tối đa 4.5MB).
app.use(express.json({ limit: '50mb' }));
app.use(express.urlencoded({ extended: true, limit: '50mb' }));

// Health check endpoint
app.get('/health', (_req: Request, res: Response) => {
  res.json({
    status: 'ok',
    service: 'Vision2026 Standalone License Server',
    version: '1.0.0',
    storage: config.databaseUrl ? 'postgres' : 'sqlite',
    timestampUtc: new Date().toISOString()
  });
});

// API Routes
app.use('/api/v1/license', licenseRoutes);
app.use('/api/v1/admin', adminRoutes);

// Phục vụ file tĩnh cho Web Admin Dashboard khi chạy local / Docker.
// Trên Vercel, thư mục public/ ở root được CDN phục vụ trực tiếp.
const publicDir = fs.existsSync(path.resolve(__dirname, '../public'))
  ? path.resolve(__dirname, '../public')
  : path.resolve(process.cwd(), 'public');

if (!config.isVercel) {
  app.use(express.static(publicDir));
}

// Fallback SPA route cho các đường dẫn không phải /api/*
// Trên Vercel, express.static bị bỏ qua nhưng includeFiles vẫn đóng gói public/index.html để `/` trả 200 trực tiếp.
app.get('*', (req: Request, res: Response) => {
  if (req.path.startsWith('/api/')) {
    res.status(404).json({ success: false, message: 'API endpoint không tồn tại.' });
    return;
  }
  const candidates = [
    path.join(publicDir, 'index.html'),
    path.resolve(process.cwd(), 'public/index.html')
  ];
  const indexHtmlPath = candidates.find((p) => fs.existsSync(p));
  if (indexHtmlPath) {
    res.sendFile(indexHtmlPath);
    return;
  }
  res.redirect(302, '/index.html');
});

// Global error handler (bắt lỗi từ asyncHandler / Express)
app.use((err: any, _req: Request, res: Response, _next: NextFunction) => {
  console.error('[LicenseServer Error]', err);
  if (res.headersSent) {
    return;
  }
  const status = typeof err?.status === 'number' ? err.status : 500;
  res.status(status).json({
    success: false,
    message: err?.message || 'Lỗi máy chủ nội bộ.'
  });
});

// Chỉ lắng nghe cổng TCP khi chạy trực tiếp trên Local / Docker (không phải Vercel Serverless).
if (!config.isVercel && require.main === module) {
  (async () => {
    try {
      console.log('=======================================================');
      console.log('🚀 INITIALIZING VISION2026 STANDALONE LICENSE SERVER');
      console.log('=======================================================');

      LicenseCrypto.ensureKeyPair(config.keysDir);
      const db = await DatabaseManager.getReadyInstance(config.dbPath);

      app.listen(config.port, config.host, () => {
        console.log(`✅ License Server is running at: http://${config.host}:${config.port}`);
        console.log(`🗄️  Storage driver: ${db.driverName}`);
        console.log(`🌐 Local Web Admin Dashboard: http://localhost:${config.port}/`);
        console.log(`📡 Network / Public NAT: http://${config.host === '0.0.0.0' ? '127.0.0.1' : config.host}:${config.port}/`);
        console.log(`🔑 Public Key API: http://localhost:${config.port}/api/v1/license/public-key`);
        console.log('=======================================================\n');
      });
    } catch (err) {
      console.error('❌ Failed to initialize License Server:', err);
      process.exit(1);
    }
  })();
}

export default app;
