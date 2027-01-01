-- The quickstart's shop with room for ciphertext in customers.email and the
-- column that holds each address's fingerprint for the lookup.
ALTER TABLE customers ALTER COLUMN email NVARCHAR(400) NOT NULL;
ALTER TABLE customers ADD email_bidx CHAR(64) NULL;
GO
CREATE INDEX IX_customers_email_bidx ON customers (email_bidx);
