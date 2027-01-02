// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

// Keep gestures, focus highlighting and zoom local to the diagram. The C# model
// owns all analysis, filters, navigation and source evidence.
customElements.define("idb-architecture-map", class extends HTMLElement {
    connectedCallback() {
        this.frame = requestAnimationFrame(() => this.mount());
    }
    disconnectedCallback() {
        cancelAnimationFrame(this.frame);
        this.controller?.abort();
        this.observer?.disconnect();
    }
    mount() {
        const scroll = this.querySelector(".a-map-scroll");
        const plane = this.querySelector(".a-map-plane");
        if (!plane || !scroll) return;
        this.controller = new AbortController();
        const signal = this.controller.signal;
        const label = this.querySelector(".a-map-percent");
        const nodes = new Map();
        const adjacent = new Map();
        for (const el of plane.querySelectorAll("[data-node]")) {
            nodes.set(el.dataset.node, el);
            adjacent.set(el.dataset.node, []);
        }
        const wires = plane.querySelectorAll(".a-wire");
        const badges = new Map();
        for (const button of plane.querySelectorAll(".a-wire-count")) {
            badges.set(button.dataset.start + "/" + button.dataset.end, button);
        }
        for (const wire of wires) {
            adjacent.get(wire.dataset.start)?.push(wire);
            adjacent.get(wire.dataset.end)?.push(wire);
        }
        let highlight = null;
        const touched = new Set();
        function mark(element, style) {
            if (!element) return;
            element.classList.add(style);
            touched.add(element);
        }
        function emphasize(target) {
            const button = target?.closest?.(".a-wire-count");
            const node = button ? adjacent.get(button.dataset.start)?.find(w => w.dataset.start === button.dataset.start &&
                w.dataset.end === button.dataset.end) : target?.closest?.("[data-node],.a-wire");
            if (highlight === node) return;
            highlight = node;
            for (const el of touched) el.classList.remove("lit", "chosen");
            touched.clear();
            plane.classList.toggle("tracing", !!node);
            if (!node) return;
            mark(node, "chosen");
            for (const edge of adjacent.get(node.dataset.node) ?? [node]) {
                mark(edge, "lit");
                mark(badges.get(edge.dataset.start + "/" + edge.dataset.end), "lit");
                mark(nodes.get(edge.dataset.start), "lit");
                mark(nodes.get(edge.dataset.end), "lit");
            }
        }
        plane.addEventListener("pointerover", e => emphasize(e.target), { signal });
        plane.addEventListener("pointerleave", () => emphasize(null), { signal });
        plane.addEventListener("focusin", e => emphasize(e.target), { signal });
        plane.addEventListener("focusout", () => emphasize(null), { signal });

        let zoom = 1;
        let automatic = true;
        const fit = () => Math.min(1, (scroll.clientWidth - 2) / plane.offsetWidth,
            (scroll.clientHeight - 2) / plane.offsetHeight);
        function scale(requested, x = scroll.clientWidth / 2, y = scroll.clientHeight / 2) {
            const next = Math.max(.04, Math.min(2.4, requested));
            const before = plane.getBoundingClientRect();
            const viewport = scroll.getBoundingClientRect();
            const anchorX = (x + viewport.left - before.left) / zoom;
            const anchorY = (y + viewport.top - before.top) / zoom;
            zoom = next;
            plane.style.zoom = String(zoom);
            label.textContent = Math.round(zoom * 100) + "%";
            const after = plane.getBoundingClientRect();
            scroll.scrollBy(after.left - viewport.left + anchorX * zoom - x,
                after.top - viewport.top + anchorY * zoom - y);
        }
        this.observer = new ResizeObserver(() => {
            if (!automatic || !scroll.clientWidth || !scroll.clientHeight) return;
            const ratio = fit();
            const threshold = nodes.size <= 2 ? .64 : .80;
            scale(ratio < threshold ? .9 : ratio);
            scroll.scrollTop = scroll.scrollLeft = 0;
        });
        this.observer.observe(scroll);
        this.addEventListener("click", e => {
            const action = e.target.closest("[data-zoom]")?.dataset.zoom;
            if (!action) return;
            automatic = false;
            scale(action === "fit" ? fit() : action === "reset" ? 1 :
                zoom * (action === "in" ? 1.2 : 1 / 1.2));
        }, { signal });
        scroll.addEventListener("wheel", e => {
            if (!e.ctrlKey) return;
            e.preventDefault();
            const rect = scroll.getBoundingClientRect();
            automatic = false;
            scale(zoom * (e.deltaY > 0 ? 1 / 1.12 : 1.12), e.clientX - rect.left, e.clientY - rect.top);
        }, { passive: false, signal });
        let drag;
        scroll.addEventListener("pointerdown", e => {
            if (e.pointerType === "touch" || e.button !== 0 || e.target.closest("button, .a-wire")) return;
            drag = [e.clientX + scroll.scrollLeft, e.clientY + scroll.scrollTop];
            scroll.setPointerCapture(e.pointerId);
            scroll.classList.add("panning");
        }, { signal });
        scroll.addEventListener("pointermove", e => {
            if (!drag) return;
            scroll.scrollLeft = drag[0] - e.clientX;
            scroll.scrollTop = drag[1] - e.clientY;
        }, { signal });
        scroll.addEventListener("lostpointercapture", () => {
            drag = null;
            scroll.classList.remove("panning");
        }, { signal });
    }
});
