// The statements the film shows, exactly as they run.
export const ORDERS = `SELECT o.id, c.name AS customer, o.status
FROM orders o JOIN customers c ON c.id = o.customer_id
ORDER BY o.id;`;
export const OUTBOX = `SELECT id, payload, attempts,
  CONVERT(CHAR(8), dispatched_at, 8) AS dispatched
FROM dbo.__outbox ORDER BY id;`;
export const ORDER_1 = `SELECT id, status FROM orders
WHERE id = 1;`;
export const OUTBOX_IDS = `SELECT id, payload
FROM dbo.__outbox;`;
export const REQUEUE = 'UPDATE dbo.__outbox SET dead = 0, attempts = 0 WHERE dead = 1 AND dispatched_at IS NULL;';
