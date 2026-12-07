import { describe, expect, it } from 'vitest';
import { parseAdoConnectionString, parsePort, redactConnectionStringSecrets } from './sanitize-connection';

describe('redactConnectionStringSecrets', () => {
  it('redacts a quoted password containing a semicolon without persisting a fragment', () => {
    const redacted = redactConnectionStringSecrets('Host=x;Password="ab;cd";Port=1');
    expect(redacted).toBe('Host=x;Password=<redacted>;Port=1');
    expect(redacted).not.toContain('cd');
  });

  it('redacts a single-quoted password containing a semicolon', () => {
    const redacted = redactConnectionStringSecrets("Host=x;Password='ab;cd';Port=1");
    expect(redacted).toBe('Host=x;Password=<redacted>;Port=1');
    expect(redacted).not.toContain('cd');
  });

  // Driver keys that compound a secret word: Npgsql `SSL Password`,
  // MySqlConnector `CertificatePassword`, `SshPassword`, `SshPassPhrase`.
  // The exact-name set missed every one, so the value reached localStorage.
  it.each([
    ['SSL Password'],
    ['SslPassword'],
    ['CertificatePassword'],
    ['SshPassword'],
    ['SshPassPhrase'],
    ['Client_Secret'],
  ])('redacts the compound secret key %s', (key) => {
    const redacted = redactConnectionStringSecrets(`Host=x;${key}=hunter2;Database=app`);
    expect(redacted).toBe(`Host=x;${key}=<redacted>;Database=app`);
    expect(redacted).not.toContain('hunter2');
  });

  it('leaves non-secret keys that merely resemble one alone', () => {
    expect(redactConnectionStringSecrets('Host=x;Passfile=/home/me/.pgpass;User Id=sa')).toBe(
      'Host=x;Passfile=/home/me/.pgpass;User Id=sa',
    );
  });
});

describe('parsePort', () => {
  it('accepts exact integer ports in range', () => {
    expect(parsePort('5432')).toBe(5432);
    expect(parsePort(' 3306 ')).toBe(3306);
    expect(parsePort(1433)).toBe(1433);
  });

  it('rejects partial, decimal, empty, and out-of-range ports', () => {
    expect(parsePort('5432abc')).toBeUndefined();
    expect(parsePort('12.5')).toBeUndefined();
    expect(parsePort('')).toBeUndefined();
    expect(parsePort('0')).toBeUndefined();
    expect(parsePort('65536')).toBeUndefined();
  });
});

/**
 * A pasted connection string is a statement of intent. Dropping its
 * TrustServerCertificate would save an entry that validates, which then fails
 * against the self-signed server the string was written for — and inventing one
 * where the string has none would waive validation the user never gave up.
 */
describe('parseAdoConnectionString TrustServerCertificate', () => {
  it('carries an explicit trust waiver', () => {
    const parsed = parseAdoConnectionString(
      'Server=db;Database=app;User Id=sa;TrustServerCertificate=True',
      'sqlserver',
    );
    expect(parsed.trustServerCertificate).toBe(true);
  });

  it('reads an explicit false as validating', () => {
    const parsed = parseAdoConnectionString(
      'Server=db;Database=app;TrustServerCertificate=False',
      'sqlserver',
    );
    expect(parsed.trustServerCertificate).toBe(false);
  });

  it('leaves it unset when the string says nothing', () => {
    const parsed = parseAdoConnectionString('Server=db;Database=app', 'sqlserver');
    expect(parsed.trustServerCertificate).toBeUndefined();
  });
});
