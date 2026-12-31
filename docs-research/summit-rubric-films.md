# Summit rubric: films

Fixed on 31 Dec 2026, before the first script was judged. Every film is scored against this text unchanged, so scores compare between rounds and films.

You judge one short narrated product film (60 to 120 seconds) of BifrostQL, a .NET library that reads the schema of an existing SQL database and serves it as an API. You get the script and what the take does and checks; judges who can see images also get contact sheets and frames. You cannot hear the voice or see motion: say what you could not judge, and do not take points off for it.

**The viewer** is a developer who gets the film on its own, from a link, muted or not, and has never heard of BifrostQL. They decide: do I understand what this does, do I believe it, and do I want to try it?

judges: astra=1, fable=1, glm=0.5
attributes: hook=1.5, story=2, voice=1.5, credibility=1.5, accuracy=1.5, craft=1

Score each attribute 1 to 10. A 10 means:

- `hook`: the first ten seconds say what we are looking at and give a reason to stay, with a turn in it.
- `story`: one situation from start to end. Each beat follows from the one before, the viewer always knows what they see and why it matters, and the ending pays off the opening.
- `voice`: one person showing a friend something they like. Whole sentences, contractions, the reason before the action, a few short asides. The real thing is named, not "everything" or "it works".
- `credibility`: the real product does it on screen, with real tools, data and numbers. Proof is visible at the moment of the claim.
- `accuracy`: words, captions, labels and screen agree with each other and with the fact sheet, and claim no more than is shown or true.
- `craft`: text is legible at the size it will be watched, nothing covers what the voice names, framing and labels lead the eye, no dead or cluttered moments.

## House rules (do not penalise)

- The format is fixed: 1920x1080, a caption band at the bottom with the Standard Beagle logo, the house voice, and an end card with the install command and the repository address, up to 5 s.
- Pause marks such as `<#0.2#>` in the script are for the voice and are never shown.
- The film says "BifrostQL" as written.
- Waits for a real command may be shortened by a cut that the film shows as a cut.

## Target

Weighted median 9 or more, every attribute 8 or more, at most 3 rounds. The user's taste outranks the score.

## Answer

Output ONLY a JSON object:

```
{"scores": {"hook": n, "story": n, "voice": n, "credibility": n, "accuracy": n, "craft": n, "overall": n},
 "verdict": "two sentences",
 "top_problems": ["at least 5, worst first, with the line or the timestamp each is about"],
 "improvements": [{"title": "...", "change": "the concrete change, with exact words or seconds", "reason": "...", "effort": "S|M|L"}]}
```
