-- How many the shop has: a column the history rule leaves out.
ALTER TABLE products ADD stock INT NOT NULL DEFAULT 10;
