// Upstream for big-table: the desktop app on the shop with 1,200 customers and 5,000 orders (see stage/desktop-film.mjs).
import {desktopFilm} from '../../stage/desktop-film.mjs';

await desktopFilm(import.meta.url, {port: Number(process.env.PORT || 5411), schema: ['db/busy-shop.sql'], open: '/orders'});
