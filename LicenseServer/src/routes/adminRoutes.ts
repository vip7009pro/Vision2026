import { Router } from 'express';
import { AdminController } from '../controllers/adminController';
import { requireAdminAuth } from '../middlewares/auth';
import { asyncHandler } from '../middlewares/asyncHandler';

const router = Router();

// Public auth route
router.post('/login', asyncHandler(AdminController.login));

// Protected routes (Requires Admin JWT Token)
router.use(requireAdminAuth);

router.get('/dashboard', asyncHandler(AdminController.getDashboard));
router.get('/clients', asyncHandler(AdminController.listClients));
router.post('/machine/revoke', asyncHandler(AdminController.revokeMachine));
router.post('/machine/suspend', asyncHandler(AdminController.suspendMachine));
router.post('/machine/activate', asyncHandler(AdminController.activateMachine));
router.post('/machine/transfer', asyncHandler(AdminController.transferMachine));
router.post('/machine/delete', asyncHandler(AdminController.deleteMachine));

router.get('/licenses', asyncHandler(AdminController.listLicenses));
router.post('/license/create', asyncHandler(AdminController.createLicense));
router.post('/license/delete', asyncHandler(AdminController.deleteLicense));

// Machine plan change (Edition & Duration)
router.post('/machine/change-plan', asyncHandler(AdminController.changeMachinePlan));

// Pending registrations & 1-click approvals
router.get('/pending-registrations', asyncHandler(AdminController.listPendingRegistrations));
router.post('/registration/approve', asyncHandler(AdminController.approveRegistration));
router.post('/registration/reject', asyncHandler(AdminController.rejectRegistration));
router.post('/registration/reset', asyncHandler(AdminController.resetRegistration));

// Backup & Migration (Xuất / Nhập toàn bộ dữ liệu sang máy chủ mới)
router.get('/data/export', asyncHandler(AdminController.exportData));
router.post('/data/import', asyncHandler(AdminController.importData));

export default router;
