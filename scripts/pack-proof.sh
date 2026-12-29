#!/usr/bin/env bash
# Proof that the packages work for an app that installs them: packs every package of
# .github/workflows/dotnet.yml into a local feed, builds small apps from that feed on
# .NET 10 and 11, and runs them (queries, NATS, OIDC, file transfer, gRPC, Claude, S3, MCP).
# Also proves that mixed versions are reported and that an app which asks for an optional
# package it does not have is refused with that package's name. Publishes nothing.
#
# Needs Docker (one NATS container), curl, unzip, python3 and the ports 18422, 18471, 18490.
# Heavy: run it on a runner, before a release or after a change to the package split.
# Its work folder stays under $TMPDIR (packages, apps, logs); fleet-run removes it with the run.
#
#   ./scripts/pack-proof.sh
set -uo pipefail
cd "$(dirname "$0")/.."
V=0.5.$(date +%s); T=$(mktemp -d); FEED=$T/feed; mkdir $FEED; FAILS=0; NATS=bifrost-split-nats-$$
cleanup() { docker rm -f $NATS >/dev/null 2>&1; [ -n "${PID:-}" ] && kill $PID 2>/dev/null; }
trap cleanup EXIT
ok() { echo "OK   $1"; }; bad() { echo "FAIL $1"; FAILS=$((FAILS+1)); }
has() { if grep -qF -- "$2" "$3"; then ok "$1"; else bad "$1 (no '$2')"; tail -25 "$3"; fi; }

echo "== pack $V"
dotnet build BifrostQL.sln -c Release -v quiet -clp:ErrorsOnly || exit 1
PACKAGES=$(sed -n '/PACKAGES: >-/,/^$/p' .github/workflows/dotnet.yml | grep -o 'src/.*')
for p in $PACKAGES; do dotnet pack "$p" -c Release --no-build -p:PackageVersion=$V -o $FEED -v quiet || exit 1; done
ls -la $FEED
for n in Grpc Oidc Mcp; do unzip -p $FEED/BifrostQL.$n.$V.nupkg '*.nuspec' > $T/$n.nuspec
  has "$n asks for exactly this Server" "id=\"BifrostQL.Server\" version=\"[$V]\"" $T/$n.nuspec; done
for n in Server Sqlite SqlServer MySql Ngsql; do unzip -p $FEED/BifrostQL.$n.$V.nupkg '*.nuspec' > $T/$n.nuspec
  has "$n asks for exactly this Core" "id=\"BifrostQL.Core\" version=\"[$V]\"" $T/$n.nuspec; done
unzip -l $FEED/BifrostQL.Core.$V.nupkg | grep -q THIRD-PARTY-NOTICES && ok "Core carries the licence notice" || bad "Core has no licence notice"
for f in $FEED/*.nupkg; do unzip -l $f | grep -qi readme || bad "$(basename $f) has no readme"; done

cat > $T/nuget.config <<X
<configuration><packageSources><clear/><add key="local" value="$FEED"/><add key="nuget" value="https://api.nuget.org/v3/index.json"/></packageSources></configuration>
X
mkapp() { # name, framework, packages...
  local d=$T/$1 f=$2; shift 2; mkdir -p $d
  { echo "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>$f</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup><ItemGroup>"
    for p in "$@"; do echo "<PackageReference Include=\"BifrostQL.$p\" Version=\"$V\"/>"; done; echo "</ItemGroup></Project>"; } > $d/app.csproj; }

echo "== mixed versions"
V2=0.5.$((${V##*.}+1)); for p in $PACKAGES; do dotnet pack "$p" -c Release --no-build -p:PackageVersion=$V2 -o $FEED -v quiet || exit 1; done
mkapp mixcore net10.0 Server Sqlite; sed -i "s|Sqlite\" Version=\"$V\"|Sqlite\" Version=\"$V2\"|" $T/mixcore/app.csproj
dotnet restore $T/mixcore > $T/out 2>&1 && bad "a mixed Server and Sqlite restores"; has "a mixed Server and Sqlite is refused" NU1107 $T/out
mkapp mixgrpc net10.0 Server Grpc; sed -i "s|Server\" Version=\"$V\"|Server\" Version=\"$V2\"|" $T/mixgrpc/app.csproj
dotnet restore $T/mixgrpc > $T/out 2>&1; grep -E "NU1[0-9]+" $T/out | cut -c1-220 | sort -u; has "a mixed Server and Grpc is reported" NU1608 $T/out

echo "== package counts and sizes"
for f in net10.0 net11.0; do for p in Core Server; do
  mkapp count-$p-$f $f $p; echo 'return 0;' > $T/count-$p-$f/Program.cs
  dotnet restore $T/count-$p-$f -v quiet || bad "restore $p $f"
  python3 - $T/count-$p-$f/obj/project.assets.json $p $f <<'P'
import json,sys,os
d=json.load(open(sys.argv[1])); root=list(d['packageFolders'])[0]; t=list(d['targets'].values())[0]
ext=[k for k in t if not k.startswith('BifrostQL.')]
b=0
for k in ext:
    base=os.path.join(root,d['libraries'][k]['path'])
    for sec in ('runtime','runtimeTargets','native'):
        for a in t[k].get(sec,{}):
            q=os.path.join(base,a)
            if a.endswith(('.dll','.so','.dylib')) and os.path.exists(q): b+=os.path.getsize(q)
print(f"COUNT {sys.argv[2]} {sys.argv[3]}: {len(ext)} packages, {b/1e6:.1f} MB:",' '.join(sorted(ext)))
P
done; done

HEAD='using BifrostQL.Core.Model; using BifrostQL.Server; using BifrostQL.Sqlite; using Microsoft.Data.Sqlite;
DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
var builder = WebApplication.CreateBuilder(args);
var db = Path.Combine(AppContext.BaseDirectory, "app.db"); File.Delete(db);
using (var c = new SqliteConnection("Data Source=" + db)) { c.Open(); using var k = c.CreateCommand(); k.CommandText = """
CREATE TABLE notes (id INTEGER PRIMARY KEY, org TEXT NOT NULL, body TEXT NOT NULL);
INSERT INTO notes (org, body) VALUES ("tenant-a", "note-a"), ("tenant-b", "note-b");
CREATE TABLE orders (id INTEGER PRIMARY KEY, status TEXT NOT NULL);
CREATE TABLE conversations (id INTEGER PRIMARY KEY, title TEXT NULL);
CREATE TABLE messages (id INTEGER PRIMARY KEY, conversation_id INTEGER NOT NULL REFERENCES conversations(id), role TEXT NOT NULL, content TEXT NULL, created_at TEXT NULL);
CREATE TABLE docs (id INTEGER PRIMARY KEY, title TEXT NULL, body TEXT NULL);
CREATE TABLE file_uploads (token_hash char(64) NOT NULL PRIMARY KEY, tenant varchar(100) NOT NULL, caller varchar(100) NOT NULL, table_name varchar(200) NOT NULL, column_name varchar(200) NOT NULL, file_key varchar(400) NOT NULL, size bigint NOT NULL, content_type varchar(127) NOT NULL, original_name varchar(255) NULL, created_at TEXT NOT NULL, expires_at TEXT NOT NULL, used_at TEXT NULL);
CREATE TABLE __outbox (id INTEGER PRIMARY KEY, aggregate TEXT NOT NULL, op TEXT NOT NULL, payload TEXT NOT NULL, tenant TEXT NULL, created_at TEXT NOT NULL DEFAULT (datetime("now")), dispatched_at TEXT NULL, attempts INTEGER NOT NULL DEFAULT 0, dead INTEGER NOT NULL DEFAULT 0);
""".Replace((char)34, (char)39); k.ExecuteNonQuery(); }
builder.Configuration["ConnectionStrings:bifrost"] = "Data Source=" + db;
builder.Configuration["BifrostQL:Provider"] = "sqlite";
builder.Configuration["BifrostQL:Path"] = "/graphql";
'
app() { printf '%s\n%s\n' "$HEAD" "$2" > $T/$1/Program.cs; dotnet build $T/$1 -c Release -v quiet -clp:ErrorsOnly > $T/$1.build 2>&1; }
start() { local n=$1; shift; dotnet $T/$n/bin/Release/$F/app.dll --urls http://127.0.0.1:18471 "$@" > $T/$n.log 2>&1 & PID=$!
  for i in $(seq 60); do curl -s -o /dev/null http://127.0.0.1:18471/ && return 0; kill -0 $PID 2>/dev/null || return 1; sleep 0.5; done; return 1; }
stop() { kill $PID 2>/dev/null; wait $PID 2>/dev/null; PID=; }
refuses() { # name, app, expected text, args: the app must end by itself with exit 3 and the text
  local n=$1 a=$2 want=$3; shift 3
  timeout 60 dotnet $T/$a/bin/Release/$F/app.dll --urls http://127.0.0.1:18471 "$@" > $T/refuse.log 2>&1; local rc=$?
  if [ $rc -ne 3 ]; then bad "$n: exit $rc, not 3"; tail -5 $T/refuse.log; else has "$n" "$want" $T/refuse.log; fi; }
gql() { curl -s -m 20 -H 'Content-Type: application/json' -H 'Accept: application/json' "${@:2}" -d "{\"query\":\"$1\"}" http://127.0.0.1:18471/graphql; }
ANON=--BifrostQL:DisableAuth=true

for F in net10.0 net11.0; do echo "=== apps on $F"
mkapp plain $F Server Sqlite
# The refusal is caught and becomes exit 3: unhandled it would abort the process, and each
# expected refusal would leave a core dump. Any other exception still aborts.
app plain 'try {
builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));
var app = builder.Build(); if (builder.Configuration["chat"] == "1") app.UseBifrostChat(); app.UseBifrostQL(); app.Run(); return 0;
} catch (InvalidOperationException e) when (e.Message.Contains("but the package BifrostQL.")) { Console.Error.WriteLine(e.Message); return 3; }' || { bad "plain builds"; cat $T/plain.build; }
start plain $ANON && gql '{ notes { data { body } } }' > $T/out; has "plain app answers a query" note-a $T/out; stop
refuses "NATS url without the package" plain "BifrostQL.Nats" $ANON --Cdc:NatsUrl=nats://127.0.0.1:4222
refuses "provider login without the package" plain "BifrostQL.Oidc" --JwtSettings:Authority=https://idp.example --JwtSettings:ClientId=x
refuses "bearer tokens without the package" plain "BifrostQL.Oidc" --JwtSettings:Bearer:Authority=https://idp.example --JwtSettings:Bearer:Audience=x
refuses "chat without the package" plain "BifrostQL.Anthropic" $ANON --chat=1 "--BifrostQL:Metadata:0=main.conversations { chat-conversations: enabled; chat-title: title }" "--BifrostQL:Metadata:1=main.messages { chat-messages: enabled; chat-role: role; chat-content: content; chat-conversation-fk: conversation_id; chat-created-at: created_at }"
mkapp nogrpc $F Server Sqlite
if app nogrpc 'builder.Services.AddBifrostGrpc(); builder.Build().Run();'; then bad "gRPC without the package compiles"; else has "gRPC without the package does not compile" AddBifrostGrpc $T/nogrpc.build; fi

echo "== NATS"
docker run -d --name $NATS --label bifrost-split=1 --memory 128m --cpus 0.5 -p 127.0.0.1:18422:4222 nats:2-alpine -js > /dev/null || bad "nats container"
mkapp nats $F Server Sqlite Nats
app nats 'await using (var nc = new NATS.Client.Core.NatsConnection(new NATS.Client.Core.NatsOpts { Url = builder.Configuration["Cdc:NatsUrl"]! })) { var js = new NATS.Client.JetStream.NatsJSContext(nc);
await js.CreateStreamAsync(new NATS.Client.JetStream.Models.StreamConfig("events", ["bifrostql.>"])); }
builder.Services.AddBifrostNats(); builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));
var app = builder.Build();
app.MapGet("/count", async () => { await using var nc = new NATS.Client.Core.NatsConnection(new NATS.Client.Core.NatsOpts { Url = builder.Configuration["Cdc:NatsUrl"]! }); var s = await new NATS.Client.JetStream.NatsJSContext(nc).GetStreamAsync("events"); return "events=" + s.Info.State.Messages; });
app.UseBifrostQL(); app.Run();' || { bad "nats app builds"; cat $T/nats.build; }
sleep 2
start nats $ANON --Cdc:NatsUrl=nats://127.0.0.1:18422 "--BifrostQL:Metadata:0=:root { outbox-table: main.__outbox }" "--BifrostQL:Metadata:1=main.orders { emit-events: insert }" || { bad "nats app starts"; tail -20 $T/nats.log; }
gql 'mutation { orders(insert: { status: \"pending\" }) }' > $T/out; cat $T/out; echo
for i in $(seq 40); do curl -s http://127.0.0.1:18471/count > $T/out; grep -q events=1 $T/out && break; sleep 0.5; done
has "an insert arrives on NATS" events=1 $T/out; stop; docker rm -f $NATS >/dev/null

echo "== OIDC"
mkapp oidc $F Server Sqlite Oidc
app oidc 'if (args.Contains("--mint")) { }
builder.Services.AddBifrostQL(o => o.AddOidc().BindStandardConfig(builder.Configuration));
var app = builder.Build();
app.Map("/mint", b => b.Run(c => c.Response.WriteAsync(new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler().CreateToken(new Microsoft.IdentityModel.Tokens.SecurityTokenDescriptor { Issuer = "https://issuer.test", Audience = "api", Expires = DateTime.UtcNow.AddMinutes(5), Claims = new Dictionary<string, object> { ["sub"] = "p1", ["tid"] = c.Request.Query["t"].ToString() },
 SigningCredentials = new(new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes(builder.Configuration["JwtSettings:Bearer:SigningKey"]!)), "HS256") }))));
app.UseBifrostQL(); app.Run();' || { bad "oidc app builds"; cat $T/oidc.build; }
start oidc --JwtSettings:Bearer:Issuer=https://issuer.test --JwtSettings:Bearer:Audience=api --JwtSettings:Bearer:SigningKey=proof-only-key-proof-only-key-0123456789 --JwtSettings:Bearer:Mapper=microsoft365 "--BifrostQL:Metadata:0=main.notes { tenant-filter: org }" || { bad "oidc app starts"; tail -20 $T/oidc.log; }
TOK=$(curl -s "http://127.0.0.1:18471/mint?t=tenant-a")
gql '{ notes { data { body } } }' -H "Authorization: Bearer $TOK" > $T/out; has "a bearer token reads its tenant" note-a $T/out
grep -q note-b $T/out && bad "a bearer token reads another tenant"
curl -s -o $T/out -w '%{http_code}' -H 'Content-Type: application/json' -d '{"query":"{ notes { data { body } } }"}' http://127.0.0.1:18471/graphql > $T/code; has "no token gets 401" 401 $T/code; stop

echo "== a hosted file transfer, signed in through the OIDC package"
mkdir -p $T/bucket
start oidc --JwtSettings:Bearer:Issuer=https://issuer.test --JwtSettings:Bearer:Audience=api --JwtSettings:Bearer:SigningKey=proof-only-key-proof-only-key-0123456789 --JwtSettings:Bearer:Mapper=microsoft365 "--BifrostQL:Metadata:0=:root { storage: \`bucket:$T/bucket;provider:local\`; file-upload-store: main.file_uploads }" "--BifrostQL:Metadata:1=main.file_uploads { visibility: hidden }" "--BifrostQL:Metadata:2=main.docs.body { file: \`maxSize:1000;upload:hosted\` }" || { bad "transfer app starts"; tail -20 $T/oidc.log; }
B=http://127.0.0.1:18471; AUTH="Authorization: Bearer $(curl -s "$B/mint?t=tenant-a")"
j() { python3 -c 'import json,sys;d=json.load(sys.stdin)["data"]
for k in sys.argv[1:]: d=d[k]
print(d)' "$@"; }
gql 'mutation { _fileUploadTarget(table: \"docs\", column: \"body\", filename: \"a.txt\", contentType: \"text/plain\", size: 11) { uploadUrl method uploadToken } }' -H "$AUTH" > $T/target; URL=$(j _fileUploadTarget uploadUrl < $T/target) || cat $T/target; TK=$(j _fileUploadTarget uploadToken < $T/target)
curl -s -o $T/out -w '%{http_code}' -X PUT -H 'Content-Type: text/plain' --data-binary 'hello world' "$B$URL" > $T/code; grep -qE '^2' $T/code && ok "the bytes are taken ($(cat $T/code))" || { bad "upload: $(cat $T/code)"; cat $T/out; }
gql "mutation { docs(insertWithFiles: { title: \\\"t\\\", body: { uploadToken: \\\"$TK\\\" } }) }" -H "$AUTH" > $T/out; has "the write takes the token" '"docs"' $T/out
gql '{ _fileDownload(table: \"docs\", column: \"body\", recordId: \"1\", disposition: ATTACHMENT) { accessUrl } }' -H "$AUTH" > $T/dl; DL=$(j _fileDownload accessUrl < $T/dl) || cat $T/dl
curl -s "$B$DL" > $T/out; has "the sealed address gives the file back without a session" 'hello world' $T/out
curl -s -o /dev/null -w '%{http_code}' "$B${DL}x" > $T/code; has "a changed address gives 404" 404 $T/code; stop

echo "== gRPC"
mkapp grpc $F Server Sqlite Grpc
app grpc 'using_grpc();
var app = builder.Build(); app.UseBifrostQL(); await app.MapBifrostGrpcAsync(); app.Run();
void using_grpc() { builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration)); builder.Services.AddBifrostGrpc(g => g.Port = 18490); }' ; sed -i '1i using BifrostQL.Server.Grpc;' $T/grpc/Program.cs
dotnet build $T/grpc -c Release -v quiet -clp:ErrorsOnly > $T/grpc.build 2>&1 || { bad "grpc app builds"; cat $T/grpc.build; }
start grpc $ANON || { bad "grpc app starts"; tail -20 $T/grpc.log; }
printf '\0\0\0\0\0' | curl -s -i --http2-prior-knowledge -H 'content-type: application/grpc' -H 'te: trailers' --data-binary @- http://127.0.0.1:18490/bifrostql.BifrostQuery/ListNotes > $T/out 2>&1
has "gRPC answers, and refuses an anonymous call" "grpc-status: 16" $T/out; stop

echo "== Anthropic, Aws, Mcp"
mkapp claude $F Server Sqlite Anthropic
app claude 'builder.Services.AddBifrostAnthropic(); builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));
var app = builder.Build(); app.UseBifrostChat(); app.UseBifrostQL(); app.MapGet("/who", () => app.Services.GetRequiredService<BifrostQL.Core.Modules.Chat.IChatCompletionService>().GetType().Name); app.Run();' || { bad "claude app builds"; cat $T/claude.build; }
ANTHROPIC_API_KEY=proof-only start claude $ANON "--BifrostQL:Metadata:0=main.conversations { chat-conversations: enabled; chat-title: title }" "--BifrostQL:Metadata:1=main.messages { chat-messages: enabled; chat-role: role; chat-content: content; chat-conversation-fk: conversation_id; chat-created-at: created_at }" || { bad "claude app starts"; tail -20 $T/claude.log; }
curl -s http://127.0.0.1:18471/who > $T/out; has "chat runs on Claude" AnthropicChatCompletionService $T/out; stop
mkapp awsmcp $F Server Sqlite Aws Mcp
app awsmcp 'BifrostQL.Aws.AwsStorageRegistration.Register();
builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration)); BifrostQL.Mcp.BifrostMcpHttpExtensions.AddBifrostMcpHttp(builder.Services);
var app = builder.Build(); app.UseBifrostQL(); BifrostQL.Mcp.BifrostMcpHttpExtensions.MapBifrostMcp(app, "/mcp"); app.MapGet("/types", () => string.Join(",", BifrostQL.Core.Storage.StorageProviderRegistry.RegisteredTypes)); app.Run();' || { bad "aws/mcp app builds"; cat $T/awsmcp.build; }
start awsmcp $ANON || { bad "aws/mcp app starts"; tail -20 $T/awsmcp.log; }
curl -s http://127.0.0.1:18471/types > $T/out; has "S3 storage is registered" s3 $T/out
curl -s -m 20 -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' -d '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"p","version":"1"}}}' http://127.0.0.1:18471/mcp > $T/out; cat $T/out | head -c 600; echo; has "the MCP server answers" jsonrpc $T/out; stop

done
dotnet tool install BifrostQL.Tool --version $V --tool-path $T/tool --configfile $T/nuget.config > $T/out 2>&1 && ok "tool installs" || { bad "tool installs"; cat $T/out; }
echo "PROOF failures: $FAILS"; [ $FAILS -eq 0 ]
