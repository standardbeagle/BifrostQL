// Upstream for erd: the desktop app on the shop, grown to fifteen tables (see stage/desktop-film.mjs).
import {desktopFilm} from '../../stage/desktop-film.mjs';

await desktopFilm(import.meta.url, {port: Number(process.env.PORT || 5401), schema: ['../quickstart/db/shop.sql', 'db/growing-shop.sql'], open: '/returns'});
