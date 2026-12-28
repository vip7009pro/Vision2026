import dotenv from 'dotenv';

dotenv.config();

export const config = {
  port: parseInt(process.env.PORT || '4000', 10),
  host: process.env.HOST || '0.0.0.0',
  nodeEnv: process.env.NODE_ENV || 'development',
  isVercel: process.env.VERCEL === '1' || Boolean(process.env.VERCEL),
  databaseUrl: (process.env.DATABASE_URL || process.env.POSTGRES_URL || '').trim(),
  dbPath: process.env.DB_PATH || './data/license.db',
  keysDir: process.env.KEYS_DIR || './keys',
  rsaPrivateKey: process.env.RSA_PRIVATE_KEY || '',
  rsaPublicKey: process.env.RSA_PUBLIC_KEY || '',
  admin: {
    username: process.env.ADMIN_USERNAME || 'admin',
    password: process.env.ADMIN_PASSWORD || 'admin@vision2026',
    jwtSecret: process.env.ADMIN_JWT_SECRET || 'vision2026-standalone-license-secret-jwt-key'
  }
};
