Feature: week-approval

Scenario: a submitter is told why
  Do submit on w1 as cole
  Do approve on w1 as cole
  Expect refused own-week
  Expect w1 is Submitted

Scenario: the creator is told why when somebody else submitted
  Do submit on w1 as cole
  Do approve on w1 as oda
  Expect refused own-week

Scenario: every earlier submitter stays barred
  Do submit on w1 as cole
  Do sendBack on w1 as cora
  Do submit on w1 as cora
  Do approve on w1 as cole
  Expect refused own-week

Scenario: a missing record names no reason
  Do submit on w1 as cole
  Do loseRecord on w1 as oda
  Do approve on w1 as cora
  Expect refused not-permitted

Scenario: an open week cannot be approved, and the refusal is not the author's
  Do approve on w1 as oda
  Expect refused not-permitted
  Expect w1 is Open

Scenario: an approved week cannot be submitted
  Do submit on w1 as cole
  Do approve on w1 as cora
  Do submit on w1 as cora
  Expect refused not-permitted
  Expect w1 is Approved
