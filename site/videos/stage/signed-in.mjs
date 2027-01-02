// The stage of a film in which several people work in one database through one
// BifrostQL host: a SQL Server database, a host with sign-in on, and pages for
// the take.
//
//   await signedInStage(stage, {name: 'Shop', schema: [...files or SQL], metadata: [...rules],
//     people: {dana: {role: 'manager'}, priya: {role: 'manager'}}, port: 5403});
//
// Actions: stage.consoleActions' own (graphql-<person>, sql-rows). Routes: /console, /sql (a second console), /settings (the
// host's own appsettings.json: BifrostQL:Metadata, read from disk).
import fs from 'node:fs';
import {HOST_PROJECT, signedIn} from './stage.mjs';
import {consolePage, settingsPage} from './console-page.mjs';

export async function signedInStage(stage, {name, schema, metadata, people, port, project = HOST_PROJECT, settings = {}, mark, size = 26}) {
  stage.build({projects: [project]});
  const db = stage.database('sqlserver', name.toLowerCase(), {name, schema});
  const signed = signedIn({issuer: 'shop-dev', audience: 'shop-api',
    people: Object.fromEntries(Object.entries(people).map(([who, p]) => [who, {name: who, roles: [p.role], claims: p.claims}]))});
  let rules;
  const start = (metadata) => { rules = metadata; return stage.startHost('host', {db, port, provider: 'sqlserver', metadata, project,
    settings: {...settings, ...signed.host.settings, BifrostQL: {...signed.host.settings.BifrostQL, ...settings.BifrostQL}},
    env: signed.host.env, readyHeaders: Object.values(signed.headers)[0]}); };
  const host = await start(metadata);

  stage.headersOf = signed.headers; // for a demo's own actions: the token stays in the stage
  stage.consoleActions({db, graphql: host.graphql, people: signed});

  stage.routes['/console'] = async () => ({body: consolePage({title: 'GraphQL'})});
  stage.routes['/sql'] = async () => ({body: consolePage({title: 'SQL Server'})});
  stage.routes['/settings'] = async () => {
    const {Metadata} = JSON.parse(fs.readFileSync(host.appsettings, 'utf8')).BifrostQL;
    if (JSON.stringify(Metadata) !== JSON.stringify(rules)) throw new Error("the host's appsettings.json does not hold the film's rules");
    return {body: settingsPage('appsettings.json', 'the BifrostQL host', {BifrostQL: {Metadata}}, {size, mark: mark ?? rules})};
  };
  stage.state.people = Object.fromEntries(Object.entries(people).map(([who, p]) => [who, {...p, token: signed.claims[who]}]));
  stage.state.db = {name: db.name};
  return {db, host, restart: start}; // restart(rules): the same host with other rules
}
