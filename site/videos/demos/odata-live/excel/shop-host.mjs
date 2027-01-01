// The one host behind the film: excel/host.mjs runs it for the recording in
// Excel, upstream.mjs for the rest of the film.
export const RULE = 'dbo.orders { tenant-filter: region }';
export const NEW_ORDER = "INSERT INTO orders (customer_id, region, status)\nOUTPUT inserted.id\nVALUES (3, 'west', 'open');";
const TENANT_CLAIM = 'bifrost:tenant'; // BifrostQL's own tenant claim (LocalAuthClaims.Tenant)

// stage.startHost's options. AllowCleartextBasicAuth is for this recording's
// loopback only: a feed that leaves the machine needs HTTPS.
export function hostOptions({db, ports, secrets, cert, key, devToken}) {
  const logins = Object.keys(secrets), bearer = {Issuer: 'shop-dev', Audience: 'shop-api'};
  return {db, port: ports.host, provider: 'sqlserver', project: 'site/videos/hosts/FrontDoorsHost', metadata: [RULE], ports: [ports.pg, ports.redis],
    settings: {BifrostQL: {DisableAuth: false}, JwtSettings: {Bearer: bearer}, PgPort: ports.pg, RedisPort: ports.redis,
      OData: {Enabled: true, AllowCleartextBasicAuth: true}, Certificate: {Path: cert.pfx}, Logins: logins.map((l) => ({User: l, Tenant: l})),
      Logging: {LogLevel: {'Microsoft.AspNetCore.Hosting.Diagnostics': 'Information'}}},
    env: {JwtSettings__Bearer__SigningKey: key, Certificate__Password: cert.password,
      ...Object.fromEntries(logins.map((l, i) => [`Logins__${i}__Secret`, secrets[l]]))},
    readyHeaders: {Authorization: `Bearer ${devToken({sub: 'west', issuer: bearer.Issuer, audience: bearer.Audience, key, claims: {[TENANT_CLAIM]: 'west'}})}`}};
}
