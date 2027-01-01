Feature: erased-undo

Scenario: an edit made before the purge is not undone
  Do edit on p1 as oda
  Do purge on p1 as oda
  Do undo on p1 as oda
  Expect p1 is Erased

Scenario: the key's next person is left alone by the undo of an earlier change
  Do edit on p1 as oda
  Do purge on p1 as oda
  Do signUp on p1 as oda
  Do undo on p1 as oda
  Expect p1 is Live

Scenario: a person restored by an undo is erased like any other
  Do delete on p1 as oda
  Do undo on p1 as oda
  Do purge on p1 as oda
  Expect p1 is Erased

Scenario: a person who goes with their household is not brought back
  Do edit on p1 as oda
  Do purgeHousehold on p1 as oda
  Do undo on p1 as oda
  Expect p1 is Erased

Scenario: the key's next person is left alone by the undo of a change of the one who went with their household
  Do edit on p1 as oda
  Do purgeHousehold on p1 as oda
  Do signUp on p1 as oda
  Do undo on p1 as oda
  Expect p1 is Live
