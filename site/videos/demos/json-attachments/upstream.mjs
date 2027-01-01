// Upstream for json-attachments: the desktop app on the quickstart's shop with a spec sheet and a file per product (see stage/desktop-film.mjs).
import {desktopFilm} from '../../stage/desktop-film.mjs';

await desktopFilm(import.meta.url, {port: Number(process.env.PORT || 5416), schema: ['../quickstart/db/shop.sql', 'db/product-docs.sql'], open: '/product_docs'});
