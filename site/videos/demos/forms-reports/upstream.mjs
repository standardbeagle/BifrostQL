// Upstream for forms-reports: the desktop app on the quickstart's shop (see stage/desktop-film.mjs).
import {desktopFilm} from '../../stage/desktop-film.mjs';

await desktopFilm(import.meta.url, {port: Number(process.env.PORT || 5781), schema: ['../quickstart/db/shop.sql'], open: '/orders'});
