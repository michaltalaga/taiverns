// Zooming and panning a picture in a frame: how large it shows and which part of it. Pure, so it is tested without a screen.

export interface Size {
    width: number;
    height: number;
}

export interface Point {
    x: number;
    y: number;
}

/** How a picture shows: `scale` screen pixels to one of its own, its centre `offset` from the frame's centre. */
export interface View {
    scale: number;
    offset: Point;
}

/** The most a picture is enlarged: this many screen pixels to one of its own. */
export const MAX_SCALE = 8;
/** What a press of zoom in multiplies the scale by, and zoom out divides it by. */
export const ZOOM_STEP = 1.25;
/** How much a wheel zooms: the scale is multiplied by e to the power of this times the pixels scrolled. */
export const WHEEL_ZOOM_PER_PIXEL = 0.002;
/** What a double-click on a fitted picture zooms to, at the least: twice its fitted size, or its own pixels if those are larger. */
export const DOUBLE_CLICK_FACTOR = 2;
/** The room a fitted picture leaves at the frame's edges, in screen pixels: more above and below, where the buttons sit at the top. */
export const FIT_MARGIN = { x: 16, y: 56 };
/** How near two scales are taken to be the same, so that rounding never leaves a fitted picture "zoomed". */
const SAME_SCALE = 1e-6;

/** A picture of a given size in a frame of a given size, and the views of it that fit the frame. */
export class Zoom {
    constructor(readonly picture: Size, readonly frame: Size) {}

    /** The whole picture in the frame, inside its margin, never larger than its own pixels. */
    get fitScale(): number {
        return Math.min(1, room(this.frame.width, FIT_MARGIN.x) / this.picture.width, room(this.frame.height, FIT_MARGIN.y) / this.picture.height);
    }

    get maxScale(): number {
        return Math.max(this.fitScale, MAX_SCALE);
    }

    /** The whole picture, centred. */
    fit(): View {
        return { scale: this.fitScale, offset: { x: 0, y: 0 } };
    }

    /** Whether the picture shows larger than it does fitted. */
    zoomed(view: View): boolean {
        return view.scale > this.fitScale + SAME_SCALE;
    }

    canZoomIn(view: View): boolean {
        return view.scale < this.maxScale - SAME_SCALE;
    }

    /** The view `factor` times larger, the point `at` (from the frame's centre) staying over the same spot of the picture. */
    zoomAt(view: View, factor: number, at: Point = { x: 0, y: 0 }): View {
        const scale = Math.min(this.maxScale, Math.max(this.fitScale, view.scale * factor));
        const grown = scale / view.scale;
        return this.clamp({ scale, offset: { x: at.x - (at.x - view.offset.x) * grown, y: at.y - (at.y - view.offset.y) * grown } });
    }

    /** A double-click: back to fitted when zoomed, and otherwise zoomed in at the point. */
    toggle(view: View, at: Point): View {
        if (this.zoomed(view)) return this.fit();
        return this.zoomAt(view, Math.max(DOUBLE_CLICK_FACTOR, 1 / this.fitScale), at);
    }

    /** The view moved by `by`, as far as the picture still covers the frame. */
    pan(view: View, by: Point): View {
        return this.clamp({ scale: view.scale, offset: { x: view.offset.x + by.x, y: view.offset.y + by.y } });
    }

    /** A picture larger than the frame keeps it covered; one smaller sits in its middle. */
    private clamp(view: View): View {
        return { scale: view.scale, offset: { x: this.clampAxis(view.offset.x, this.picture.width * view.scale, this.frame.width), y: this.clampAxis(view.offset.y, this.picture.height * view.scale, this.frame.height) } };
    }

    private clampAxis(offset: number, shown: number, frame: number): number {
        if (shown <= frame) return 0;
        const slack = (shown - frame) / 2;
        return Math.min(slack, Math.max(-slack, offset));
    }
}

/** A side of the frame less its margin at both ends; at least half of it, in a frame too small for the margin. */
function room(side: number, margin: number): number {
    return Math.max(side / 2, side - 2 * margin);
}

/** Pixels a wheel scrolled, whatever unit the browser counted them in. */
const pixelsPerWheelUnit = [1, 16, 800];

/** What a wheel's scroll multiplies the scale by: up enlarges, down shrinks. */
export function wheelFactor(deltaY: number, deltaMode: number): number {
    return Math.exp(-deltaY * (pixelsPerWheelUnit[deltaMode] ?? 1) * WHEEL_ZOOM_PER_PIXEL);
}

/** How far a pointer may wander between press and release and still be a click, not a drag. */
export const CLICK_WOBBLE = 4;

/** A press on the picture's frame: a drag moves the picture, and a click beside the picture closes it. */
export class Press {
    private dragged = false;

    constructor(private readonly start: Point, private readonly onPicture: boolean) {}

    /** How far the pointer has gone since the press, once it is a drag; null while it may still be a click. */
    moveTo(point: Point): Point | null {
        const by = { x: point.x - this.start.x, y: point.y - this.start.y };
        if (Math.hypot(by.x, by.y) > CLICK_WOBBLE) this.dragged = true;
        return this.dragged ? by : null;
    }

    /** Whether letting go closes the picture: a click that missed it. */
    get closes(): boolean {
        return !this.dragged && !this.onPicture;
    }
}

/** Two fingers on the frame: the picture grows as they spread, shrinks as they close, and follows them as they move. */
export class Pinch {
    constructor(private readonly from: View, private readonly start: readonly [Point, Point]) {}

    /** The view with the fingers now at `fingers`, in the order they went down, from the frame's centre. */
    view(zoom: Zoom, fingers: readonly [Point, Point]): View {
        const apart = distance(this.start);
        const spread = apart === 0 ? 1 : distance(fingers) / apart;
        const [was, is] = [midpoint(this.start), midpoint(fingers)];
        return zoom.pan(zoom.zoomAt(this.from, spread, was), { x: is.x - was.x, y: is.y - was.y });
    }
}

function distance([a, b]: readonly [Point, Point]): number {
    return Math.hypot(b.x - a.x, b.y - a.y);
}

function midpoint([a, b]: readonly [Point, Point]): Point {
    return { x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 };
}

/** Whether a click on a picture's link opens it here: a plain left click. Ctrl, Cmd, Shift or Alt leaves it to the browser, which opens a new tab or window. */
export function opensHere(click: Pick<MouseEvent, "button" | "ctrlKey" | "metaKey" | "shiftKey" | "altKey">): boolean {
    return click.button === 0 && !click.ctrlKey && !click.metaKey && !click.shiftKey && !click.altKey;
}
