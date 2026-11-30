#!/usr/bin/env node
/**
 * @bifrostql/codegen CLI
 *
 * Reads a BifrostQL .proto schema and emits typed TypeScript interfaces — one
 * file per message + a barrel `index.ts` re-export.
 *
 * Usage:
 *   bifrostql-codegen --proto-file <path> --out <dir> [--grants <response.json>]
 *
 * `--grants` adds `grants.ts` (the `Grant` union + `GRANTS` constant read from
 * a saved GraphQL response carrying `_policyGrants`) beside the message files
 * and re-exports it from the barrel. It always rides a proto source.
 *
 * The server does not publish its .proto text, so the proto always comes from a
 * file (generate it with `ProtoSchemaGenerator.GenerateProto(model)`).
 */

import { mkdir, readFile, writeFile } from "node:fs/promises";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { parseProto } from "./proto-parser.js";
import { emitSchema, grantCatalogue, type EmittedFile, type GrantResponse } from "./ts-emitter.js";

export interface CliOptions {
  protoFile: string | null;
  grantsFile: string | null;
  outDir: string;
  help: boolean;
}

/**
 * Parses argv (excluding `node` and the script path) into structured options.
 * Throws Error on unknown flags or missing values.
 */
export function parseArgs(argv: readonly string[]): CliOptions {
  const opts: CliOptions = {
    protoFile: null,
    grantsFile: null,
    outDir: "./generated",
    help: false,
  };

  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    switch (arg) {
      case "-h":
      case "--help":
        opts.help = true;
        break;
      case "--endpoint":
      case "--header":
        // Removed: --endpoint queried a `_proto` field the server never exposed, so
        // it failed on every run. Name the replacement instead of "unknown argument".
        throw new Error(
          `${arg} is not supported: the server does not publish its .proto. ` +
            "Generate it with ProtoSchemaGenerator.GenerateProto(model) and pass --proto-file",
        );
      case "--proto-file": {
        const value = argv[++i];
        if (!value) throw new Error("--proto-file requires a value");
        opts.protoFile = value;
        break;
      }
      case "--grants": {
        const value = argv[++i];
        if (!value) throw new Error("--grants requires a value");
        opts.grantsFile = value;
        break;
      }
      case "--out": {
        const value = argv[++i];
        if (!value) throw new Error("--out requires a value");
        opts.outDir = value;
        break;
      }
      default:
        throw new Error(`unknown argument '${arg}'`);
    }
  }

  return opts;
}

/** The usage text printed by `--help`. */
export const USAGE = `@bifrostql/codegen — emit typed TypeScript interfaces from a BifrostQL .proto schema

Usage:
  bifrostql-codegen --proto-file <path> --out <dir> [--grants <path>]

Options:
  --proto-file <path>    Path to a local .proto file (offline mode)
  --grants     <path>    Saved GraphQL response containing _policyGrants; adds
                         grants.ts (Grant union + GRANTS) to the barrel. Needs
                         --proto-file.
  --out        <dir>     Output directory for generated .ts files (default: ./generated)
  -h, --help             Show this help and exit

Notes:
  The server does not publish its .proto text. Generate it from your model with
  BifrostQL.Core.Schema.ProtoSchemaGenerator.GenerateProto(model), check it in,
  and pass it with --proto-file.
`;

/** Loads the .proto text named by `--proto-file`. */
export async function loadProtoText(opts: CliOptions): Promise<string> {
  if (!opts.protoFile) throw new Error("--proto-file must be provided");
  return await readFile(resolve(opts.protoFile), "utf8");
}

/**
 * Loads the saved `_policyGrants` response named by `--grants`. Codegen needs
 * the FULL projection: `_policyGrants` is every grant the model's policy
 * metadata names, but a caller lacking the admin role sees `_dbSchema`
 * narrowed to what it may read, so a non-admin `_grants` alongside a non-empty
 * catalogue is the tell that the catalogue may be short. Warn, do not fail —
 * a dedicated codegen identity may legitimately carry no admin role.
 */
export async function loadGrantResponse(
  grantsFile: string,
  stderr: (text: string) => void,
): Promise<GrantResponse> {
  const response = JSON.parse(await readFile(resolve(grantsFile), "utf8")) as GrantResponse;
  const grants = response.data?._grants;
  const hasAdmin = Array.isArray(grants) && grants.includes("admin");
  if (grantCatalogue(response).length > 0 && !hasAdmin) {
    stderr(
      "warning: grant response may be narrowed (_grants lacks admin); use admin credentials or a dedicated codegen identity\n",
    );
  }
  return response;
}

/** Writes every generated file under outDir, creating directories as needed. */
export async function writeFiles(outDir: string, files: readonly EmittedFile[]): Promise<void> {
  const absoluteOut = resolve(outDir);
  await mkdir(absoluteOut, { recursive: true });
  for (const file of files) {
    const target = join(absoluteOut, file.filename);
    await mkdir(dirname(target), { recursive: true });
    await writeFile(target, file.content, "utf8");
  }
}

/** Pretty-prints the summary table to stdout. */
export function printSummary(files: readonly EmittedFile[], outDir: string): void {
  const nameWidth = Math.max(8, ...files.map((f) => f.filename.length));
  const sizeWidth = 8;
  const header = `${"file".padEnd(nameWidth)}  ${"bytes".padStart(sizeWidth)}`;
  const sep = `${"-".repeat(nameWidth)}  ${"-".repeat(sizeWidth)}`;
  process.stdout.write(`Wrote ${files.length} file(s) to ${resolve(outDir)}\n`);
  process.stdout.write(header + "\n");
  process.stdout.write(sep + "\n");
  for (const file of files) {
    process.stdout.write(
      `${file.filename.padEnd(nameWidth)}  ${String(file.content.length).padStart(sizeWidth)}\n`,
    );
  }
}

/** Top-level entry point. Returns the process exit code. */
export async function main(argv: readonly string[]): Promise<number> {
  let opts: CliOptions;
  try {
    opts = parseArgs(argv);
  } catch (err) {
    process.stderr.write(`error: ${(err as Error).message}\n\n${USAGE}`);
    return 2;
  }

  if (opts.help) {
    process.stdout.write(USAGE);
    return 0;
  }

  if (!opts.protoFile) {
    const missing = opts.grantsFile
      ? "--grants requires --proto-file (grants.ts is emitted beside the proto output)"
      : "--proto-file must be provided";
    process.stderr.write(`error: ${missing}\n\n${USAGE}`);
    return 2;
  }

  try {
    const grants = opts.grantsFile
      ? await loadGrantResponse(opts.grantsFile, (text) => process.stderr.write(text))
      : undefined;
    const protoText = await loadProtoText(opts);
    const schema = parseProto(protoText);
    const files = emitSchema(schema, grants);
    await writeFiles(opts.outDir, files);
    printSummary(files, opts.outDir);
    return 0;
  } catch (err) {
    process.stderr.write(`error: ${(err as Error).message}\n`);
    return 1;
  }
}

// Run when invoked directly (not when imported by tests).
const isDirectInvocation = (() => {
  if (typeof process === "undefined" || !process.argv[1]) return false;
  try {
    return resolve(process.argv[1]) === resolve(fileURLToPath(import.meta.url));
  } catch {
    return false;
  }
})();

if (isDirectInvocation) {
  main(process.argv.slice(2)).then(
    (code) => process.exit(code),
    (err) => {
      process.stderr.write(`fatal: ${(err as Error).stack ?? String(err)}\n`);
      process.exit(1);
    },
  );
}
