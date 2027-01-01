// Upstream for query-to-dashboard: the desktop app on the pivot film's shop, two years of orders (see stage/desktop-film.mjs).
import {desktopFilm} from '../../stage/desktop-film.mjs';

await desktopFilm(import.meta.url, {port: Number(process.env.PORT || 5406), schema: ['../pivot/db/shop-two-years.sql'], open: '/orders'});
