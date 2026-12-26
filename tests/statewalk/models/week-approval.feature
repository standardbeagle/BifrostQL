Feature: week-approval

Scenario: a submitter is told why
  Do submit on cole as person
  Do approve on cole as person
  Expect refused own-week
  Expect w1 is Submitted

Scenario: the creator is told why when somebody else submitted
  Do submit on cole as person
  Do approve on oda as person
  Expect refused own-week

Scenario: every earlier submitter stays barred
  Do submit on cole as person
  Do sendBack on cora as person
  Do submit on cora as person
  Do approve on cole as person
  Expect refused own-week

Scenario: a missing record names no reason
  Do submit on cole as person
  Do loseRecord on w1 as person
  Do approve on cora as person
  Expect refused not-permitted

Scenario: an open week cannot be approved, and the refusal is not the author's
  Do approve on oda as person
  Expect refused not-permitted
  Expect w1 is Open

Scenario: an approved week cannot be submitted
  Do submit on cole as person
  Do approve on cora as person
  Do submit on cora as person
  Expect refused not-permitted
  Expect w1 is Approved
