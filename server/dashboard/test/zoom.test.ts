// The lightbox's zoom: what a picture shows at, where it moves, and which clicks close it or open it at all.

import { describe, expect, it } from "vitest";
import { CLICK_WOBBLE, FIT_MARGIN, MAX_SCALE, opensHere, Pinch, type Point, Press, type View, wheelFactor, Zoom, ZOOM_STEP } from "../src/zoom";

const frame = { width: 1000, height: 800 };
const large = new Zoom({ width: 4000, height: 2000 }, frame);
const small = new Zoom({ width: 200, height: 100 }, frame);

/** The spot of the picture, in its own pixels from its centre, under a point of the frame. */
function spotUnder(view: View, at: Point): Point {
    return { x: (at.x - view.offset.x) / view.scale, y: (at.y - view.offset.y) / view.scale };
}

/** Whether the picture, shown at the view, covers the frame wherever it is larger than it. */
function coversFrame(zoom: Zoom, view: View): boolean {
    const halfWidth = (zoom.picture.width * view.scale) / 2;
    const halfHeight = (zoom.picture.height * view.scale) / 2;
    const coversX = halfWidth * 2 <= frame.width ? view.offset.x === 0 : Math.abs(view.offset.x) <= halfWidth - frame.width / 2;
    const coversY = halfHeight * 2 <= frame.height ? view.offset.y === 0 : Math.abs(view.offset.y) <= halfHeight - frame.height / 2;
    return coversX && coversY;
}

describe("fitting a picture", () => {
    it("shrinks a large picture until it is whole in the frame, inside its margin, and centres it", () => {
        const view = large.fit();
        expect(large.picture.width * view.scale).toBeLessThanOrEqual(frame.width - 2 * FIT_MARGIN.x);
        expect(large.picture.height * view.scale).toBeLessThanOrEqual(frame.height - 2 * FIT_MARGIN.y);
        expect(Math.max(large.picture.width * view.scale / frame.width, large.picture.height * view.scale / frame.height)).toBeGreaterThan(0.75);
        expect(view.offset).toEqual({ x: 0, y: 0 });
        expect(large.zoomed(view)).toBe(false);
    });

    it("never enlarges a small picture beyond its own pixels", () => {
        expect(small.fit().scale).toBe(1);
    });

    it("still shows a picture in a frame too small for the margin", () => {
        const tiny = new Zoom({ width: 400, height: 400 }, { width: 80, height: 80 });
        expect(tiny.fitScale).toBeGreaterThan(0);
        expect(400 * tiny.fitScale).toBeLessThanOrEqual(80);
    });
});

describe("zooming", () => {
    it("keeps the spot under the pointer where it is", () => {
        const at = { x: 120, y: -80 };
        const before = large.fit();
        const after = large.zoomAt(before, 3, at);
        expect(after.scale).toBeGreaterThan(before.scale);
        expect(large.zoomed(after)).toBe(true);
        const [was, is] = [spotUnder(before, at), spotUnder(after, at)];
        expect(is.x).toBeCloseTo(was.x);
        expect(is.y).toBeCloseTo(was.y);
    });

    it("goes no smaller than fitted, and no larger than the most it enlarges", () => {
        expect(large.zoomAt(large.fit(), 1 / ZOOM_STEP).scale).toBe(large.fitScale);
        const most = large.zoomAt(large.fit(), 10_000);
        expect(most.scale).toBe(MAX_SCALE);
        expect(large.canZoomIn(most)).toBe(false);
        expect(large.canZoomIn(large.fit())).toBe(true);
    });

    it("centres the picture again as it zooms back out to fitted", () => {
        const zoomedIn = large.zoomAt(large.fit(), 4, { x: 400, y: 300 });
        expect(zoomedIn.offset).not.toEqual({ x: 0, y: 0 });
        expect(large.zoomAt(zoomedIn, 1 / 100).offset).toEqual({ x: 0, y: 0 });
    });

    it("zooms in at a double-click on a fitted picture, to at least twice its size or its own pixels, and back out at the next", () => {
        const fitted = large.fit();
        const zoomedIn = large.toggle(fitted, { x: 100, y: 50 });
        expect(zoomedIn.scale).toBeGreaterThanOrEqual(Math.max(fitted.scale * 2, 1));
        expect(large.toggle(zoomedIn, { x: 100, y: 50 })).toEqual(fitted);
        expect(small.toggle(small.fit(), { x: 0, y: 0 }).scale).toBe(2);
    });

    it("enlarges when the wheel scrolls up and shrinks when it scrolls down, a line further than a pixel", () => {
        expect(wheelFactor(-100, 0)).toBeGreaterThan(1);
        expect(wheelFactor(100, 0)).toBeLessThan(1);
        expect(wheelFactor(-100, 0) * wheelFactor(100, 0)).toBeCloseTo(1);
        expect(wheelFactor(-3, 1)).toBeGreaterThan(wheelFactor(-3, 0));
    });
});

describe("moving a picture", () => {
    it("doesn't move a picture that fits", () => {
        expect(small.pan(small.fit(), { x: 300, y: -200 })).toEqual(small.fit());
        expect(large.pan(large.fit(), { x: 300, y: -200 })).toEqual(large.fit());
    });

    it("moves a zoomed picture as far as it still covers the frame", () => {
        const zoomedIn = large.zoomAt(large.fit(), 4);
        const nudged = large.pan(zoomedIn, { x: 30, y: -20 });
        expect(nudged.offset).toEqual({ x: zoomedIn.offset.x + 30, y: zoomedIn.offset.y - 20 });
        for (const by of [{ x: 1e6, y: 0 }, { x: -1e6, y: 0 }, { x: 0, y: 1e6 }, { x: 0, y: -1e6 }]) {
            const flung = large.pan(zoomedIn, by);
            expect(coversFrame(large, flung)).toBe(true);
            expect(flung.scale).toBe(zoomedIn.scale);
        }
    });
});

describe("pinching", () => {
    const start: [Point, Point] = [{ x: -50, y: 0 }, { x: 50, y: 0 }];

    it("enlarges as the fingers spread, keeping the spot between them, and shrinks back as they close, no smaller than fitted", () => {
        const fitted = large.fit();
        const pinch = new Pinch(fitted, start);
        const spread = pinch.view(large, [{ x: -150, y: 0 }, { x: 150, y: 0 }]);
        expect(spread.scale).toBeCloseTo(fitted.scale * 3);
        expect(spotUnder(spread, { x: 0, y: 0 })).toEqual(spotUnder(fitted, { x: 0, y: 0 }));
        expect(pinch.view(large, start)).toEqual(fitted);
        expect(pinch.view(large, [{ x: -5, y: 0 }, { x: 5, y: 0 }])).toEqual(fitted);
    });

    it("moves a zoomed picture with the fingers as they move together", () => {
        const zoomedIn = large.zoomAt(large.fit(), 4);
        const moved = new Pinch(zoomedIn, start).view(large, [{ x: -20, y: 30 }, { x: 80, y: 30 }]);
        expect(moved.scale).toBeCloseTo(zoomedIn.scale);
        expect(moved.offset.x).toBeCloseTo(zoomedIn.offset.x + 30);
        expect(moved.offset.y).toBeCloseTo(zoomedIn.offset.y + 30);
    });
});

describe("pressing beside or on the picture", () => {
    const at = { x: 50, y: 50 };

    it("closes on a click beside the picture, and not on one on it", () => {
        expect(new Press(at, false).closes).toBe(true);
        expect(new Press(at, true).closes).toBe(false);
    });

    it("takes a wobble for a click, and anything further for a drag, which moves the picture and closes nothing", () => {
        const wobble = new Press(at, false);
        expect(wobble.moveTo({ x: at.x + CLICK_WOBBLE, y: at.y })).toBeNull();
        expect(wobble.closes).toBe(true);

        const drag = new Press(at, false);
        expect(drag.moveTo({ x: at.x + 40, y: at.y - 10 })).toEqual({ x: 40, y: -10 });
        expect(drag.moveTo({ x: at.x + 1, y: at.y })).toEqual({ x: 1, y: 0 });
        expect(drag.closes).toBe(false);
    });
});

describe("clicking a picture's link", () => {
    const plain = { button: 0, ctrlKey: false, metaKey: false, shiftKey: false, altKey: false };

    it("opens it here on a plain left click", () => {
        expect(opensHere(plain)).toBe(true);
    });

    it("leaves a click with Ctrl, Cmd, Shift or Alt, or another button, to the browser", () => {
        for (const click of [{ ctrlKey: true }, { metaKey: true }, { shiftKey: true }, { altKey: true }, { button: 1 }]) expect([click, opensHere({ ...plain, ...click })]).toEqual([click, false]);
    });
});
