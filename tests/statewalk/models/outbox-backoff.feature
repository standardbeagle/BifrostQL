Feature: outbox-backoff

Scenario: other orders go while order 1 waits, and order 1's events arrive in order
  Do changeOrder1 on outbox as shop
  Do poll on outbox as shop
  Do changeOrder1Again on outbox as shop
  Do changeAnotherOrder on outbox as shop
  Do poll on outbox as shop
  Do changeAnotherOrder on outbox as shop
  Do poll on outbox as shop
  Do mend on outbox as shop
  Do poll on outbox as shop
  Do backoffEnds on outbox as shop

Scenario: a re-queued event is retried like a new one
  Do changeOrder1 on outbox as shop
  Do poll on outbox as shop
  Do backoffEnds on outbox as shop
  Do requeue on outbox as shop
  Do poll on outbox as shop
  Do backoffEnds on outbox as shop
  Do mend on outbox as shop
  Do requeue on outbox as shop
