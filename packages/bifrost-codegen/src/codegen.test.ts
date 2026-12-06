import { mkdtemp, readdir, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { afterEach, describe, expect, it, vi } from "vitest";
import { parseProto } from "./proto-parser.js";
import {
  emitEnum,
  emitMessage,
  emitGrants,
  emitSchema,
  emitSharedBarrelReexport,
  mapProtoType,
  SHARED_PACKAGE_GENERATED_DIR,
} from "./ts-emitter.js";
import { main, parseArgs, USAGE, writeFiles } from "./cli.js";

const POLICY_GRANTS = {
  data: {
    _policyGrants: ["team.manage", "rates.view_cost", "team.manage"],
    _grants: ["admin", "team.manage"],
  },
};

const TWO_MESSAGE_SCHEMA = `
syntax = "proto3";

package bifrostql;

// A user row pulled from the users table.
message UserRow {
  int32 id = 1;
  string name = 2;
  optional string email = 3;
  bool isActive = 4;
  /* Friend ids in adjacency list form */
  repeated int64 friendIds = 5;
}

message OrderRow {
  int32 orderId = 1;
  optional double total = 2;
  bytes payload = 3;
  Status status = 4;
}

enum Status {
  PENDING = 0;
  SHIPPED = 1;
  DELIVERED = 2;
}
`;

describe("proto-parser", () => {
  it("parses a two-message schema with comments and primitives", () => {
    const schema = parseProto(TWO_MESSAGE_SCHEMA);

    expect(schema.packageName).toBe("bifrostql");
    expect(schema.messages).toHaveLength(2);
    expect(schema.enums).toHaveLength(1);

    const user = schema.messages[0]!;
    expect(user.name).toBe("UserRow");
    expect(user.fields).toEqual([
      { name: "id", type: "int32", repeated: false, optional: false, number: 1, oneof: null },
      { name: "name", type: "string", repeated: false, optional: false, number: 2, oneof: null },
      { name: "email", type: "string", repeated: false, optional: true, number: 3, oneof: null },
      { name: "isActive", type: "bool", repeated: false, optional: false, number: 4, oneof: null },
      { name: "friendIds", type: "int64", repeated: true, optional: false, number: 5, oneof: null },
    ]);

    const order = schema.messages[1]!;
    expect(order.name).toBe("OrderRow");
    expect(order.fields.map((f) => f.type)).toEqual(["int32", "double", "bytes", "Status"]);
    expect(order.fields[1]!.optional).toBe(true);

    expect(schema.enums[0]!).toEqual({
      name: "Status",
      values: [
        { name: "PENDING", number: 0 },
        { name: "SHIPPED", number: 1 },
        { name: "DELIVERED", number: 2 },
      ],
    });
  });

  it("flattens oneof fields into the parent message", () => {
    const schema = parseProto(`
      syntax = "proto3";
      message Envelope {
        string table = 1;
        oneof payload {
          UserRow user_row = 2;
          OrderRow order_row = 3;
        }
      }
    `);

    expect(schema.messages[0]!.fields.map((f) => f.name)).toEqual([
      "table",
      "user_row",
      "order_row",
    ]);
    expect(schema.messages[0]!.fields[1]!.type).toBe("UserRow");
    expect(schema.messages[0]!.fields.map((f) => f.oneof)).toEqual([
      null,
      "payload",
      "payload",
    ]);
  });

  it("tolerates field options and reserved declarations", () => {
    const schema = parseProto(`
      syntax = "proto3";
      message Thing {
        reserved 4, 5;
        int32 id = 1 [deprecated = true];
      }
    `);
    expect(schema.messages[0]!.fields).toHaveLength(1);
    expect(schema.messages[0]!.fields[0]!.number).toBe(1);
  });

  it("throws with line/column information on bad syntax", () => {
    expect(() =>
      parseProto(`
        syntax = "proto3";
        message Bad {
          int32 = 1;
        }
      `),
    ).toThrowError(/line \d+, column \d+/);
  });

  it("rejects non-proto3 syntax", () => {
    expect(() => parseProto('syntax = "proto2";')).toThrowError(/proto3/);
  });

  it("ignores import and option statements", () => {
    const schema = parseProto(`
      syntax = "proto3";
      import "google/protobuf/empty.proto";
      option go_package = "example/foo";
      message X { int32 a = 1; }
    `);
    expect(schema.messages).toHaveLength(1);
  });
});

describe("ts-emitter", () => {
  it("emits the sorted deduplicated grant catalogue", () => {
    expect(emitGrants(POLICY_GRANTS)).toMatchInlineSnapshot(`
      "export type Grant = 'rates.view_cost' | 'team.manage';
      export const GRANTS: readonly Grant[] = ['rates.view_cost', 'team.manage'] as const;
      "
    `);
  });

  it("escapes grant string literals and emits empty catalogues", () => {
    expect(emitGrants({ data: { _policyGrants: ["a'b\\c"], _grants: [] } })).toContain(
      "'a\\'b\\\\c'",
    );
    expect(emitGrants({ data: { _policyGrants: [], _grants: [] } })).toBe(
      "export type Grant = never;\nexport const GRANTS: readonly Grant[] = [] as const;\n",
    );
  });

  it("maps every BifrostQL-emitted scalar type", () => {
    expect(mapProtoType("int32")).toBe("number");
    expect(mapProtoType("uint32")).toBe("number");
    expect(mapProtoType("sint32")).toBe("number");
    expect(mapProtoType("fixed32")).toBe("number");
    expect(mapProtoType("sfixed32")).toBe("number");
    // 64-bit columns reach the client as decimal strings (the server's BigInt
    // scalar never writes a JSON number, which JSON.parse rounds past 2^53).
    expect(mapProtoType("int64")).toBe("string");
    expect(mapProtoType("uint64")).toBe("string");
    expect(mapProtoType("sint64")).toBe("string");
    expect(mapProtoType("fixed64")).toBe("string");
    expect(mapProtoType("sfixed64")).toBe("string");
    expect(mapProtoType("float")).toBe("number");
    expect(mapProtoType("double")).toBe("number");
    expect(mapProtoType("string")).toBe("string");
    expect(mapProtoType("bool")).toBe("boolean");
    // Blob columns reach the client as base64 strings (ReaderEnum writes
    // Convert.ToBase64String), never as raw bytes.
    expect(mapProtoType("bytes")).toBe("string");
  });

  it("types every scalar field as the value JSON.parse yields for a server-shaped row", () => {
    // A row as the server serializes it: blob columns via Convert.ToBase64String,
    // 64-bit integers as decimal strings (BigInt scalar). The binary client and
    // GraphQL over HTTP both hand the consumer JSON.parse of this text.
    const schema = parseProto(`
      syntax = "proto3";
      message BlobRow {
        int32 id = 1;
        int64 big = 2;
        double ratio = 3;
        string name = 4;
        bool active = 5;
        bytes payload = 6;
      }
    `);
    const serverJson = JSON.stringify({
      id: 7,
      big: "9007199254740993",
      ratio: 0.5,
      name: "row",
      active: true,
      payload: Buffer.from([0, 1, 2, 255]).toString("base64"),
    });
    const decoded = JSON.parse(serverJson) as Record<string, unknown>;

    const emitted = emitMessage(schema.messages[0]!);
    for (const field of schema.messages[0]!.fields) {
      const declared = new RegExp(`^  ${field.name}: (\\w+);$`, "m").exec(emitted)?.[1];
      expect(declared, field.name).toBe(mapProtoType(field.type));
      expect(typeof decoded[field.name], `${field.name} (${field.type})`).toBe(declared);
    }
  });

  it("passes message references through unchanged", () => {
    expect(mapProtoType("UserRow")).toBe("UserRow");
  });

  it("emits a strict TypeScript interface for a message", () => {
    const schema = parseProto(TWO_MESSAGE_SCHEMA);
    const text = emitMessage(schema.messages[0]!);
    expect(text).toBe(
      [
        "export interface UserRow {",
        "  id: number;",
        "  name: string;",
        "  email: string | null;",
        "  isActive: boolean;",
        "  friendIds: string[];",
        "}",
        "",
      ].join("\n"),
    );
  });

  it("emits oneof members as optional properties, the server's BifrostMessage shape", () => {
    // Shape of ProtoSchemaGenerator.AppendBifrostMessage: one row per table
    // inside `oneof payload`, so a message carries at most one of them.
    const schema = parseProto(`
      syntax = "proto3";
      message BifrostMessage {
        string table = 1;
        oneof payload {
          UserRow users_row = 2;
          OrderRow orders_row = 3;
        }
      }
    `);
    expect(emitMessage(schema.messages[0]!)).toBe(
      [
        "export interface BifrostMessage {",
        "  table: string;",
        "  users_row?: UserRow;",
        "  orders_row?: OrderRow;",
        "}",
        "",
      ].join("\n"),
    );
  });

  it("emits snake_case field names as plain JS identifiers", () => {
    const schema = parseProto(`
      syntax = "proto3";
      message Weird {
        string valid_snake = 1;
      }
    `);
    // Snake_case is a valid JS identifier, so it should NOT be quoted.
    const text = emitMessage(schema.messages[0]!);
    expect(text).toContain("valid_snake: string;");
  });

  it("emits a plain (non-const) enum mirror", () => {
    const schema = parseProto(TWO_MESSAGE_SCHEMA);
    const text = emitEnum(schema.enums[0]!);
    // Plain `enum`, not `const enum`: value imports/re-exports of it must work
    // under isolatedModules (a const enum is erased and breaks those consumers).
    expect(text).not.toContain("const enum");
    expect(text).toBe(
      [
        "export enum Status {",
        "  PENDING = 0,",
        "  SHIPPED = 1,",
        "  DELIVERED = 2,",
        "}",
        "",
      ].join("\n"),
    );
  });

  it("emits cross-file imports for message/enum field references", () => {
    const schema = parseProto(TWO_MESSAGE_SCHEMA);
    const files = emitSchema(schema);

    // OrderRow has a `status: Status` field — Status is an enum (value import).
    const order = files.find((f) => f.filename === "OrderRow.ts")!;
    expect(order.content).toContain('import { Status } from "./Status.js";');

    // UserRow references only scalars — it needs no cross-file imports.
    const user = files.find((f) => f.filename === "UserRow.ts")!;
    expect(user.content).not.toContain("import");
  });

  it("uses `import type` for message references and skips self-references", () => {
    const schema = parseProto(`
      syntax = "proto3";
      message Node {
        Node parent = 1;
        Leaf leaf = 2;
      }
      message Leaf { int32 id = 1; }
    `);
    const files = emitSchema(schema);
    const node = files.find((f) => f.filename === "Node.ts")!;
    // Leaf is a message → import type; Node self-reference is not imported.
    expect(node.content).toContain('import type { Leaf } from "./Leaf.js";');
    expect(node.content).not.toContain('from "./Node.js"');
  });

  it("emits one file per message + per enum + an index barrel", () => {
    const schema = parseProto(TWO_MESSAGE_SCHEMA);
    const files = emitSchema(schema);

    const filenames = files.map((f) => f.filename).sort();
    expect(filenames).toEqual(["OrderRow.ts", "Status.ts", "UserRow.ts", "index.ts"].sort());

    for (const file of files) {
      expect(file.content.startsWith("// AUTO-GENERATED by @bifrostql/codegen")).toBe(true);
    }

    const index = files.find((f) => f.filename === "index.ts")!;
    expect(index.content).toContain('export type { UserRow } from "./UserRow.js";');
    expect(index.content).toContain('export type { OrderRow } from "./OrderRow.js";');
    expect(index.content).toContain('export { Status } from "./Status.js";');
  });
});

describe("cli argv parsing", () => {
  it("parses --grants", () => {
    expect(parseArgs(["--grants", "grants.json"]).grantsFile).toBe("grants.json");
  });
  it("parses --proto-file + --out", () => {
    const opts = parseArgs(["--proto-file", "schema.proto", "--out", "./gen"]);
    expect(opts.protoFile).toBe("schema.proto");
    expect(opts.outDir).toBe("./gen");
    expect(opts.help).toBe(false);
  });

  it("refuses --endpoint and --header, naming --proto-file", () => {
    // --endpoint queried a `_proto` field the server never exposed; it failed on
    // every run after connecting. It is refused up front with the replacement.
    expect(() => parseArgs(["--endpoint", "ws://localhost:5000/bifrost-ws"])).toThrowError(
      /--endpoint is not supported.*--proto-file/,
    );
    expect(() => parseArgs(["--header", "Authorization=Bearer token"])).toThrowError(
      /--header is not supported.*--proto-file/,
    );
  });

  it("recognises --help and -h", () => {
    expect(parseArgs(["--help"]).help).toBe(true);
    expect(parseArgs(["-h"]).help).toBe(true);
  });

  it("rejects unknown flags", () => {
    expect(() => parseArgs(["--nope"])).toThrowError(/unknown argument/);
  });

  it("requires a value for --out", () => {
    expect(() => parseArgs(["--out"])).toThrowError(/--out requires a value/);
  });

  it("USAGE names --proto-file and no longer offers --endpoint", () => {
    expect(USAGE).toContain("--proto-file");
    expect(USAGE).not.toContain("--endpoint");
  });
});

describe("shared-package output convention", () => {
  it("emits the generated namespace under the conventional sub-dir", () => {
    expect(SHARED_PACKAGE_GENERATED_DIR).toBe("generated");
  });

  it("emits a barrel re-export line the @bifrostql/types index can use", () => {
    expect(emitSharedBarrelReexport()).toBe('export * from "./generated/index.js";');
  });

  it("writes generated files + barrel into a package src/generated dir", async () => {
    const root = await mkdtemp(join(tmpdir(), "bifrostql-codegen-shared-"));
    try {
      // Simulate `--out <pkg>/src/generated`: the CLI writes the emitted files
      // (one per message/enum + index barrel) into the shared package's
      // generated namespace.
      const generatedDir = join(root, "src", SHARED_PACKAGE_GENERATED_DIR);
      const schema = parseProto(TWO_MESSAGE_SCHEMA);
      await writeFiles(generatedDir, emitSchema(schema));

      const barrel = await readFile(join(generatedDir, "index.ts"), "utf8");
      expect(barrel).toContain('export type { UserRow } from "./UserRow.js";');
      expect(barrel).toContain('export { Status } from "./Status.js";');

      // The package's own src/index.ts re-exports the generated namespace via
      // the convention helper — proving the codegen output integrates without
      // the consumer hand-writing per-message lines.
      const reexport = emitSharedBarrelReexport();
      expect(reexport).toContain(SHARED_PACKAGE_GENERATED_DIR);
      expect(reexport).toContain("index.js");
    } finally {
      await rm(root, { recursive: true, force: true });
    }
  });
});

describe("writeFiles", () => {
  it("writes every emitted file to disk under the target directory", async () => {
    const dir = await mkdtemp(join(tmpdir(), "bifrostql-codegen-test-"));
    try {
      const schema = parseProto(TWO_MESSAGE_SCHEMA);
      const files = emitSchema(schema);
      await writeFiles(dir, files);

      const userContent = await readFile(join(dir, "UserRow.ts"), "utf8");
      expect(userContent).toContain("export interface UserRow");
      const indexContent = await readFile(join(dir, "index.ts"), "utf8");
      expect(indexContent).toContain('UserRow } from "./UserRow.js"');
    } finally {
      await rm(dir, { recursive: true, force: true });
    }
  });
});

describe("grant catalogue beside the proto output", () => {
  const SAMPLE_PROTO = fileURLToPath(new URL("../fixtures/sample.proto", import.meta.url));
  const GRANT_BARREL_LINES = [
    'export type { Grant } from "./grants.js";',
    'export { GRANTS } from "./grants.js";',
  ];

  afterEach(() => {
    vi.restoreAllMocks();
  });

  it("emitSchema lands grants.ts and exactly two barrel lines when a catalogue is supplied", () => {
    const schema = parseProto(TWO_MESSAGE_SCHEMA);
    const files = emitSchema(schema, POLICY_GRANTS);

    const filenames = files.map((f) => f.filename).sort();
    expect(filenames).toEqual(
      ["OrderRow.ts", "Status.ts", "UserRow.ts", "grants.ts", "index.ts"].sort(),
    );

    const grants = files.find((f) => f.filename === "grants.ts")!;
    expect(grants.content.startsWith("// AUTO-GENERATED by @bifrostql/codegen")).toBe(true);
    expect(grants.content).toContain(emitGrants(POLICY_GRANTS));

    const index = files.find((f) => f.filename === "index.ts")!;
    const grantLines = index.content.split("\n").filter((line) => line.includes("grants.js"));
    expect(grantLines).toEqual(GRANT_BARREL_LINES);
    // The message/enum lines are untouched.
    expect(index.content).toContain('export type { UserRow } from "./UserRow.js";');
    expect(index.content).toContain('export { Status } from "./Status.js";');
  });

  it("emitSchema with an empty catalogue emits `never` and adds NO barrel line", () => {
    const schema = parseProto(TWO_MESSAGE_SCHEMA);
    const files = emitSchema(schema, { data: { _policyGrants: [], _grants: ["admin"] } });

    const grants = files.find((f) => f.filename === "grants.ts")!;
    expect(grants.content).toContain("export type Grant = never;");
    expect(grants.content).toContain("export const GRANTS: readonly Grant[] = [] as const;");

    const index = files.find((f) => f.filename === "index.ts")!;
    expect(index.content).not.toContain("grants.js");
  });

  async function runMain(args: readonly string[]): Promise<{ code: number; stderr: string }> {
    let stderr = "";
    vi.spyOn(process.stdout, "write").mockImplementation(() => true);
    vi.spyOn(process.stderr, "write").mockImplementation((chunk) => {
      stderr += String(chunk);
      return true;
    });
    const code = await main(args);
    return { code, stderr };
  }

  async function withTempDir<T>(fn: (dir: string) => Promise<T>): Promise<T> {
    const dir = await mkdtemp(join(tmpdir(), "bifrostql-codegen-grants-"));
    try {
      return await fn(dir);
    } finally {
      await rm(dir, { recursive: true, force: true });
    }
  }

  it("--proto-file + --grants writes grants.ts beside the messages and wires the barrel", async () => {
    await withTempDir(async (dir) => {
      const grantsFile = join(dir, "response.json");
      await writeFile(grantsFile, JSON.stringify(POLICY_GRANTS), "utf8");
      const outDir = join(dir, "generated");

      const { code, stderr } = await runMain([
        "--proto-file", SAMPLE_PROTO, "--grants", grantsFile, "--out", outDir,
      ]);
      expect(stderr).toBe("");
      expect(code).toBe(0);

      const grants = await readFile(join(outDir, "grants.ts"), "utf8");
      expect(grants).toContain("export type Grant = 'rates.view_cost' | 'team.manage';");
      const user = await readFile(join(outDir, "UserRow.ts"), "utf8");
      expect(user).toContain("export interface UserRow");
      const index = await readFile(join(outDir, "index.ts"), "utf8");
      for (const line of GRANT_BARREL_LINES) expect(index).toContain(line);
    });
  });

  it("warns on stderr (exit 0) when _policyGrants is non-empty but _grants lacks admin", async () => {
    await withTempDir(async (dir) => {
      const grantsFile = join(dir, "narrowed.json");
      await writeFile(
        grantsFile,
        JSON.stringify({ data: { _policyGrants: ["team.manage"], _grants: ["team.manage"] } }),
        "utf8",
      );
      const outDir = join(dir, "generated");

      const { code, stderr } = await runMain([
        "--proto-file", SAMPLE_PROTO, "--grants", grantsFile, "--out", outDir,
      ]);
      expect(code).toBe(0);
      expect(stderr).toMatch(/^warning: .*narrowed/);
      // The narrowed catalogue is still emitted, beside the proto output.
      const grants = await readFile(join(outDir, "grants.ts"), "utf8");
      expect(grants).toContain("export type Grant = 'team.manage';");
      await readFile(join(outDir, "UserRow.ts"), "utf8");
    });
  });

  it("--grants without --proto-file fails naming the flag", async () => {
    await withTempDir(async (dir) => {
      const grantsFile = join(dir, "response.json");
      await writeFile(grantsFile, JSON.stringify(POLICY_GRANTS), "utf8");

      const { code, stderr } = await runMain(["--grants", grantsFile, "--out", join(dir, "gen")]);
      expect(code).toBe(2);
      expect(stderr).toMatch(/^error: --grants requires --proto-file \(/);
    });
  });
});

// @bifrostql/types ships src/generated as committed output of this emitter
// over fixtures/sample.proto. Nothing regenerated it when the emitter changed,
// so the package kept shipping `export const enum Status` (which isolated
// transpilers cannot value-import) long after emitEnum moved to `enum`. This
// pins the committed files to what the emitter produces today.
describe("committed @bifrostql/types generated output", () => {
  const SAMPLE_PROTO = fileURLToPath(new URL("../fixtures/sample.proto", import.meta.url));
  const GENERATED_DIR = fileURLToPath(
    new URL(`../../@bifrostql/types/src/${SHARED_PACKAGE_GENERATED_DIR}/`, import.meta.url),
  );
  const REGENERATE =
    'regenerate: pnpm --sort --filter "@bifrostql/codegen..." build && node packages/bifrost-codegen/dist/cli.js ' +
    "--proto-file packages/bifrost-codegen/fixtures/sample.proto --out packages/@bifrostql/types/src/generated";

  it("matches emitSchema(fixtures/sample.proto) file for file, byte for byte", async () => {
    const files = emitSchema(parseProto(await readFile(SAMPLE_PROTO, "utf8")));
    expect(files.length).toBeGreaterThan(1);

    const committed = (await readdir(GENERATED_DIR)).sort();
    expect(committed, REGENERATE).toEqual(files.map((f) => f.filename).sort());
    for (const file of files) {
      const onDisk = await readFile(join(GENERATED_DIR, file.filename), "utf8");
      expect(onDisk, `${file.filename}: ${REGENERATE}`).toBe(file.content);
    }
  });
});
