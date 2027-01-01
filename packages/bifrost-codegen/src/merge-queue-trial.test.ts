import { expect, it } from "vitest";

// A throwaway test for a live run of the merge queue: green on a pull request, red in a batch.
it("merge queue trial fails only in a batch", () => {
  expect(process.env.GITHUB_REF ?? "").not.toMatch(/^refs\/heads\/merge-batch\//);
});
