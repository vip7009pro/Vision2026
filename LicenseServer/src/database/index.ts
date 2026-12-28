import { config } from '../config';
import { PostgresLicenseDatabase } from './postgresAdapter';
import { SqliteLicenseDatabase } from './sqliteAdapter';
import type { ILicenseDatabase } from './types';

export * from './types';
export * from './dataMigration';

export class DatabaseManager {
  private static instance: ILicenseDatabase | null = null;

  public static getInstance(dbPath?: string): ILicenseDatabase {
    if (!this.instance) {
      if (config.databaseUrl) {
        this.instance = new PostgresLicenseDatabase(config.databaseUrl);
      } else {
        this.instance = new SqliteLicenseDatabase(dbPath || config.dbPath);
      }
    }
    return this.instance;
  }

  public static async getReadyInstance(dbPath?: string): Promise<ILicenseDatabase> {
    const db = this.getInstance(dbPath);
    await db.ensureInitialized();
    return db;
  }

  public static resetInstance(): void {
    this.instance = null;
  }
}
