-- The shop's own side of the webhook: BifrostQL writes the inbox row, this does the rest.
CREATE TABLE webhook_inbox (
  id bigserial PRIMARY KEY,
  source text NOT NULL,
  received_at timestamptz NOT NULL DEFAULT now(),
  delivery_id text,
  payload jsonb NOT NULL,
  processed_at timestamptz,
  error text,
  headers jsonb,
  CONSTRAINT webhook_already_received UNIQUE (source, delivery_id)
);

CREATE TABLE payments (
  id int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  order_id int NOT NULL REFERENCES orders(id),
  amount numeric(10, 2) NOT NULL,
  paid_at timestamptz NOT NULL DEFAULT now()
);

CREATE FUNCTION take_payment(event jsonb) RETURNS void LANGUAGE plpgsql AS $$
DECLARE
  paid_order int := (event #>> '{data,object,client_reference_id}')::int;
BEGIN
  IF event ->> 'type' IS DISTINCT FROM 'checkout.session.completed' THEN
    RETURN;
  END IF;
  UPDATE orders SET status = 'paid' WHERE id = paid_order;
  IF NOT FOUND THEN
    RAISE EXCEPTION 'There is no order %', paid_order;
  END IF;
  INSERT INTO payments (order_id, amount)
  VALUES (paid_order, (event #>> '{data,object,amount_total}')::numeric / 100);
END $$;

CREATE FUNCTION process_webhook(inbox_id bigint) RETURNS void LANGUAGE plpgsql AS $$
BEGIN
  PERFORM take_payment(payload) FROM webhook_inbox WHERE id = inbox_id;
  UPDATE webhook_inbox SET processed_at = now(), error = NULL WHERE id = inbox_id;
EXCEPTION WHEN OTHERS THEN
  UPDATE webhook_inbox SET error = SQLERRM WHERE id = inbox_id;
END $$;

CREATE FUNCTION webhook_inbox_after_insert() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  PERFORM process_webhook(NEW.id);
  RETURN NULL;
END $$;

CREATE TRIGGER webhook_inbox_after_insert AFTER INSERT ON webhook_inbox
  FOR EACH ROW EXECUTE FUNCTION webhook_inbox_after_insert();
