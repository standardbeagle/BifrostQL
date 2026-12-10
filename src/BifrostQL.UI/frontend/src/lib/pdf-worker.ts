/**
 * Points edit-db's PDF viewer at the pdf.js worker this app bundles, served by the local host,
 * so rendering a PDF (the grid's content panel, the SQL console's binary cells) makes no
 * network request. Imported once for its effect by every module that can show a PDF.
 */
import { setPdfWorkerSrc } from "@standardbeagle/edit-db";
import pdfWorkerUrl from "pdfjs-dist/build/pdf.worker.min.mjs?url";

setPdfWorkerSrc(pdfWorkerUrl);
