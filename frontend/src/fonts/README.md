# Fonts

Every face the site uses, served from this repository rather than fetched from Google Fonts while the
page builds. `next/font/google` downloads each family at build time, so a build — in CI, in the Docker
image, or on the production server — failed outright whenever fonts.googleapis.com was slow, blocked or
unreachable, which it is from some of the networks this is deployed on.

Each file is the upstream font from the `google/fonts` repository, subsetted to the ranges the site
actually renders (Latin and Latin Extended, plus Arabic for the two Persian families) and converted to
woff2. The variable families keep their weight axis, so one file covers every weight in use.

| File | Family | Weights | Upstream |
| --- | --- | --- | --- |
| `vazirmatn-var.woff2` | Vazirmatn | 100–900 (variable) | `ofl/vazirmatn/Vazirmatn[wght].ttf` |
| `almarai-400/700/800.woff2` | Almarai | 400, 700, 800 | `ofl/almarai/` |
| `archivo-var.woff2` | Archivo | 100–900 (variable) | `ofl/archivo/Archivo[wdth,wght].ttf` |
| `space-grotesk-var.woff2` | Space Grotesk | 300–700 (variable) | `ofl/spacegrotesk/SpaceGrotesk[wght].ttf` |
| `bigshot-one-400.woff2` | Bigshot One | 400 | `ofl/bigshotone/` |
| `timmana-400.woff2` | Timmana | 400 | `ofl/timmana/` |
| `unna-400/700.woff2` | Unna | 400, 700 | `ofl/unna/` |
| `walter-turncoat-400.woff2` | Walter Turncoat | 400 | `apache/walterturncoat/` |

Licences for all of them are in `LICENSES.txt` (SIL Open Font License, except Walter Turncoat: Apache 2.0).
Both licences allow redistribution with the notice kept, which is what that file is.

To refresh one: take the upstream `.ttf`, subset it to the same ranges and save it as woff2 —

    python -m fontTools.subset UPSTREAM.ttf --flavor=woff2 --layout-features='*' \
      --unicodes='U+0000-00FF,U+0100-02AF,U+2000-206F,U+20AC,U+0600-06FF,U+FB50-FDFF,U+FE70-FEFF' \
      --output-file=NAME.woff2
