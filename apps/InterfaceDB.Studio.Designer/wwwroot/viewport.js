// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

// Only layout metrics cross the native boundary. All source content stays in Razor.
window.idbViewport = {
    fit(view) {
        const scroller = view?.querySelector(".d-scroll");
        const board = scroller?.firstElementChild;
        if (!board) return 100;

        const previous = board.style.zoom;
        try {
            // The diagram reflows at smaller widths. Check the rendered result at each step.
            for (let zoom = 100; zoom >= 50; zoom -= 5) {
                board.style.zoom = zoom + "%";
                if (scroller.scrollHeight <= scroller.clientHeight + 1 &&
                    scroller.scrollWidth <= scroller.clientWidth + 1) return zoom;
            }
            return 50;
        } finally {
            board.style.zoom = previous;
            scroller.scrollTop = scroller.scrollLeft = 0;
        }
    },
    reveal(results) {
        const item = results?.querySelector('[aria-current="true"]');
        if (item && results.clientHeight > 0) item.scrollIntoView({ block: "nearest", inline: "nearest" });
    }
};
