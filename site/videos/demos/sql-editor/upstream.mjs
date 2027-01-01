// Upstream for sql-editor: the desktop app on the quickstart's shop (see stage/desktop-film.mjs).
import {desktopFilm} from '../../stage/desktop-film.mjs';

await desktopFilm(import.meta.url, {port: Number(process.env.PORT || 5396), schema: ['../quickstart/db/shop.sql'], open: '/orders'});
