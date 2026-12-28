import { Request, Response, NextFunction, RequestHandler } from 'express';

/**
 * Bọc handler async cho Express 4 để tự động chuyển Promise rejection
 * sang global error middleware thay vì làm treo request.
 */
export function asyncHandler(
  fn: (req: Request, res: Response, next: NextFunction) => Promise<any>
): RequestHandler {
  return (req, res, next) => {
    Promise.resolve(fn(req, res, next)).catch(next);
  };
}
