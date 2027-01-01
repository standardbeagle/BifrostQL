import { describe, expect, it } from "vitest";
import { joinErrors } from "./join-errors.js";

describe("joinErrors", () => {
  it.each([
    [["name is too short.", "email is not valid."], "name is too short. email is not valid."],
    [["a", "b"], "a; b"],
    [["only one."], "only one."],
    [[], ""],
  ])("%j reads as one message", (errors, message) => {
    expect(joinErrors(errors)).toBe(message);
  });
});
