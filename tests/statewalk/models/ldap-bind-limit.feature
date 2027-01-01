Feature: ldap-bind-limit

Scenario: a known address signs in while the account's window is full
  Do beginRight on home as client
  Do heldSignsIn on home as client
  Do beginWrong on away as client
  Do beginWrong on away as client
  Do beginWrong on home as client
  Do knownFails on home as client
  Do heldFails on away as client
  Do heldFails on away as client
  Do beginRight on home as client
  Do knownSignsIn on home as client

Scenario: failures from one address leave a new address its own window
  Do beginWrong on away as client
  Do beginWrong on away as client
  Do beginRight on away as client
  Expect refused rate-limited
  Do beginRight on home as client
  Do heldSignsIn on home as client

Scenario: sign-ins one after another do not add up
  Do beginRight on home as client
  Do heldSignsIn on home as client
  Do beginRight on home as client
  Do knownSignsIn on home as client
  Do beginRight on home as client
  Do knownSignsIn on home as client
  Do beginRight on home as client
  Do knownSignsIn on home as client

Scenario: a known address has more sign-ins in progress than its window with the account
  Do beginRight on home as client
  Do heldSignsIn on home as client
  Do beginRight on home as client
  Do beginRight on home as client
  Do beginRight on home as client
  Do beginRight on home as client
  Expect refused rate-limited

Scenario: a day without a sign-in makes a known address new
  Do beginRight on home as client
  Do heldSignsIn on home as client
  Do dayPasses on svc as client
  Do beginRight on home as client
  Do beginRight on home as client
  Do beginRight on home as client
  Expect refused rate-limited

Scenario: a store that gives no answer uses up no window
  Do beginWrong on home as client
  Do beginWrong on home as client
  Do heldLosesTheStore on home as client
  Do heldLosesTheStore on home as client
  Do beginRight on home as client
  Do heldSignsIn on home as client
  Do beginWrong on home as client
  Do knownLosesTheStore on home as client

Scenario: login names that differ only in case share one count
  Do beginWrong on home as client
  Do beginWrongOtherCase on home as client
  Do beginWrongOtherCase on home as client
  Expect refused rate-limited
  Do beginWrongOtherCase on away as client
  Do beginRight on away as client
  Expect refused rate-limited
