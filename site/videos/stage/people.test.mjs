// node --test site/videos/stage/people.test.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import {selectColumns, signedIn} from './stage.mjs';

const people = signedIn({issuer: 'shop-dev', audience: 'shop-api', people: {
  ana: {name: 'Ana', roles: ['support'], claims: {tenant: '1'}},
  ben: {name: 'Ben'},
}});

test('each person gets their own token, signed with the key the host reads', () => {
  const [body, sig] = [people.tokens.ana.split('.').slice(0, 2).join('.'), people.tokens.ana.split('.')[2]];
  assert.equal(sig, crypto.createHmac('sha256', people.host.env.JwtSettings__Bearer__SigningKey).update(body).digest('base64url'));
  assert.equal(people.headers.ana.Authorization, `Bearer ${people.tokens.ana}`);
  const {sub, name, role, tenant, iss, aud} = people.claims.ana;
  assert.deepEqual({sub, name, role, tenant, iss, aud}, {sub: 'ana', name: 'Ana', role: ['support'], tenant: '1', iss: 'shop-dev', aud: 'shop-api'});
  assert.equal(people.claims.ben.sub, 'ben');
  assert.equal(people.claims.ben.tenant, undefined);
});

test('the signing key stays out of the settings the host writes to disk', () => {
  assert.equal(people.host.settings.BifrostQL.DisableAuth, false);
  assert.ok(!JSON.stringify(people.host.settings).includes(people.host.env.JwtSettings__Bearer__SigningKey));
});

test('a select list names its columns by alias, and a comma inside a call is no column', () => {
  assert.deepEqual(selectColumns('SELECT TOP 7 t.Name AS company, j.Customer FROM dbo.Job j'), ['company', 'j.Customer']);
  assert.deepEqual(selectColumns("SELECT CONVERT(varchar(10), PlacedOn, 23) AS placed, id FROM orders"), ['placed', 'id']);
});
