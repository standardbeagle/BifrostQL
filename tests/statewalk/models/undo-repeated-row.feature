Feature: undo-repeated-row

Scenario: a row edited twice is put back, also when the undo stops after every step
  Do editTwice on s1 as ann
  Do undoOneStep on s1 as ann
  Do undoOneStep on s1 as ann
  Do undo on s1 as ann
  Expect s1 is Undone

Scenario: a single undone edit is known by its record, not by its stamps
  Do edit on s1 as ann
  Do undoOneStep on s1 as ann
  Do undo on s1 as ann
  Expect s1 is Undone

Scenario: an edit made between two steps of the undo stays
  Do editTwice on s1 as ann
  Do undoOneStep on s1 as ann
  Do somebodyEdits on s1 as ann
  Do undo on s1 as ann
  Expect s1 is Partial

Scenario: a row inserted under the key of a deleted one stays
  Do insertAndDelete on s1 as ann
  Do somebodyTakesTheKey on s1 as ann
  Do undo on s1 as ann
  Expect s1 is Partial

Scenario: a write made once every step is done does not change how the undo ends
  Do editAndDelete on s1 as ann
  Do undoOneStep on s1 as ann
  Do undoOneStep on s1 as ann
  Do somebodyEdits on s1 as ann
  Do undo on s1 as ann
  Expect s1 is Undone
