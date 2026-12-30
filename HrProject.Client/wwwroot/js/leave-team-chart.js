const mountedCharts = new WeakMap();
const minZoom = 10;
const maxZoom = 200;

export function mount(chart) {
    if (!chart || mountedCharts.has(chart)) return;

    const viewport = chart.querySelector(".team-tree-viewport");
    const stage = chart.querySelector(".team-tree-stage");
    const tree = chart.querySelector(".team-tree");
    const output = chart.querySelector("output");
    const zoomOut = chart.querySelector('[data-zoom="out"]');
    const zoomIn = chart.querySelector('[data-zoom="in"]');
    let percent = 100;
    let drag = null;
    let left = 0;
    let top = 0;
    viewport.classList.add("is-interactive");

    function moveTo(x, y) {
        const bounds = tree.getBoundingClientRect();
        const visibleWidth = Math.min(40, bounds.width, viewport.clientWidth);
        const visibleHeight = Math.min(40, bounds.height, viewport.clientHeight);
        left = Math.max(visibleWidth - bounds.width, Math.min(viewport.clientWidth - visibleWidth, x));
        top = Math.max(visibleHeight - bounds.height, Math.min(viewport.clientHeight - visibleHeight, y));
        stage.style.transform = `translate(${left}px, ${top}px)`;
    }

    function setZoom(next, pointer) {
        if (next === percent) return;
        const previous = percent;
        const frame = viewport.getBoundingClientRect();
        const x = pointer ? pointer.clientX - frame.left - viewport.clientLeft : viewport.clientWidth / 2;
        const y = pointer ? pointer.clientY - frame.top - viewport.clientTop : viewport.clientHeight / 2;
        percent = next;
        tree.style.setProperty("--team-tree-zoom", `${percent}%`);
        output.textContent = `${percent}%`;
        zoomOut.disabled = percent <= minZoom;
        zoomIn.disabled = percent >= maxZoom;

        const ratio = percent / previous;
        moveTo(x - (x - left) * ratio, y - (y - top) * ratio);
    }

    function stepZoom(step, pointer) {
        if (step < 0 && percent <= minZoom) return;
        setZoom(Math.max(minZoom, Math.min(maxZoom, percent + step)), pointer);
    }

    function fitTree() {
        setZoom(fit(viewport, tree, percent));
        const bounds = tree.getBoundingClientRect();
        moveTo((viewport.clientWidth - bounds.width) / 2, parseFloat(getComputedStyle(viewport).paddingTop));
    }

    zoomOut.addEventListener("click", () => stepZoom(-10));
    zoomIn.addEventListener("click", () => stepZoom(10));
    chart.querySelector('[data-zoom="fit"]').addEventListener("click", fitTree);
    chart.querySelector('[data-zoom="reset"]').addEventListener("click", () => setZoom(100));

    viewport.addEventListener("wheel", event => {
        if (!event.ctrlKey || event.deltaY === 0) return;
        event.preventDefault();
        stepZoom(event.deltaY < 0 ? 10 : -10, event);
    }, { passive: false });

    viewport.addEventListener("pointerdown", event => {
        if (event.pointerType !== "mouse" || event.button !== 0 ||
            event.target.closest(".team-member, a, button")) return;
        drag = {
            id: event.pointerId, x: event.clientX, y: event.clientY,
            left, top
        };
        viewport.setPointerCapture(event.pointerId);
        viewport.classList.add("is-panning");
        event.preventDefault();
    });

    viewport.addEventListener("pointermove", event => {
        if (drag?.id !== event.pointerId) return;
        moveTo(drag.left + event.clientX - drag.x, drag.top + event.clientY - drag.y);
    });

    function endPan(event) {
        if (drag?.id !== event.pointerId) return;
        drag = null;
        viewport.classList.remove("is-panning");
    }

    viewport.addEventListener("pointerup", endPan);
    viewport.addEventListener("pointercancel", endPan);
    viewport.addEventListener("lostpointercapture", endPan);
    viewport.addEventListener("keydown", event => {
        if (event.target !== viewport) return;
        const directions = { ArrowLeft: [48, 0], ArrowRight: [-48, 0], ArrowUp: [0, 48], ArrowDown: [0, -48] };
        const direction = directions[event.key];
        if (!direction) return;
        event.preventDefault();
        moveTo(left + direction[0], top + direction[1]);
    });
    mountedCharts.set(chart, {
        fitTree,
        centerMatch(match) {
            const frame = viewport.getBoundingClientRect();
            const card = match.getBoundingClientRect();
            moveTo(left + (frame.left + frame.width / 2) - (card.left + card.width / 2),
                top + (frame.top + frame.height / 2) - (card.top + card.height / 2));
        }
    });
    fitTree();
}

export function focusMatch(chart) {
    const match = chart?.querySelector(".team-member.is-search-match");
    if (match) mountedCharts.get(chart)?.centerMatch(match);
}

export function fitChart(chart) {
    mountedCharts.get(chart)?.fitTree();
}

function fit(viewport, tree, currentPercent) {
    const style = getComputedStyle(viewport);
    const width = viewport.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight);
    const height = viewport.clientHeight - parseFloat(style.paddingTop) - parseFloat(style.paddingBottom);
    const bounds = tree.getBoundingClientRect();
    if (width <= 0 || height <= 0 || bounds.width <= 0 || bounds.height <= 0)
        return currentPercent;

    return Math.max(1, Math.min(100, Math.floor(currentPercent * Math.min(width / bounds.width, height / bounds.height))));
}
