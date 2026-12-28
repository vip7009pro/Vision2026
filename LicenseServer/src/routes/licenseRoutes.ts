import { Router } from 'express';
import { LicenseController } from '../controllers/licenseController';
import { asyncHandler } from '../middlewares/asyncHandler';

const router = Router();

router.post('/activate', asyncHandler(LicenseController.activate));
router.post('/heartbeat', asyncHandler(LicenseController.heartbeat));
router.get('/public-key', asyncHandler(LicenseController.getPublicKey));
router.post('/offline-sign', asyncHandler(LicenseController.offlineSign));

// Auto-registration & 1-click approval workflow
router.post('/auto-register', asyncHandler(LicenseController.autoRegister));
router.get('/check-registration', asyncHandler(LicenseController.checkRegistration));

export default router;
