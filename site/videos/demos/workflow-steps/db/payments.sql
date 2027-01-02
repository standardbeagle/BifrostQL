-- What two separate calls left behind: order 5 is paid once and has two payments.
CREATE TABLE payments (
    id       INT IDENTITY PRIMARY KEY,
    order_id INT NOT NULL REFERENCES orders(id),
    amount   DECIMAL(10, 2) NOT NULL
);
UPDATE orders SET status = 'paid' WHERE id = 5;
INSERT INTO payments (order_id, amount) VALUES (5, 378.00), (5, 378.00);
