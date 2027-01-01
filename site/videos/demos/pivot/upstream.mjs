// Upstream for pivot: the desktop app on the shop with two years of orders (see stage/desktop-film.mjs).
import {desktopFilm} from '../../stage/desktop-film.mjs';

await desktopFilm(import.meta.url, {port: Number(process.env.PORT || 5391), schema: ['db/shop-two-years.sql'], open: '/orders'});
