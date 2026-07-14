import type { Icon } from '@platform/interop';

/**
 * Gallery branding (SEP-973): an inline data-URI SVG monogram so the demo stays
 * self-contained (no asset server), matching the desks' convention. The gallery is
 * violet — deliberately not the trader's blue or the sales desk's teal. Used by rung 4
 * to show icons riding a registration, and reused wherever a rung wants branding.
 */
export const GALLERY_ICON: Icon = {
  src:
    "data:image/svg+xml,<svg xmlns='http://www.w3.org/2000/svg' width='48' height='48'>" +
    "<rect width='48' height='48' rx='10' fill='%237c5cff'/>" +
    "<text x='24' y='34' font-family='sans-serif' font-size='26' font-weight='700' fill='white' text-anchor='middle'>G</text></svg>",
  mimeType: 'image/svg+xml',
  sizes: '48x48',
};
