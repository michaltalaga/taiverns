// A picture shown over the page, as large as the window allows, to zoom into and move around: the wheel, a double-click,
// two fingers or the buttons zoom, a drag moves it, and a click beside it, Escape or the close button closes it.

import type { ComponentChildren } from "preact";
import { useEffect, useRef, useState } from "preact/hooks";
import { lightboxTools } from "../words";
import { Pinch, type Point, Press, type Size, type View, Zoom, ZOOM_STEP, wheelFactor } from "../zoom";

export function Lightbox({ src, label, onClose }: { src: string; label: string; onClose: () => void }) {
    const dialog = useRef<HTMLDialogElement>(null);
    const stage = useRef<HTMLDivElement>(null);
    const press = useRef<{ press: Press; from: View } | null>(null);
    const pinch = useRef<Pinch | null>(null);
    /** The pointers down on the frame, by id, where each is now. */
    const fingers = useRef(new Map<number, Point>());
    const [frame, setFrame] = useState<Size | null>(null);
    const [picture, setPicture] = useState<Size | null>(null);
    const [view, setView] = useState<View | null>(null);
    const [dragging, setDragging] = useState(false);
    const zoom = frame !== null && picture !== null ? new Zoom(picture, frame) : null;
    const closed = useRef(onClose);
    closed.current = onClose;

    // Shown modal, the page behind it out of reach; however it closes, Escape included, the owner is told.
    useEffect(() => {
        const element = dialog.current!;
        const close = () => closed.current();
        element.showModal();
        element.addEventListener("close", close);
        return () => {
            element.removeEventListener("close", close);
            if (element.open) element.close();
        };
    }, []);

    useEffect(() => {
        const measure = () => setFrame(sizeOf(stage.current!));
        measure();
        window.addEventListener("resize", measure);
        return () => window.removeEventListener("resize", measure);
    }, []);

    // A new frame or picture shows it whole again: a resized window, or a preview that changed size.
    useEffect(() => {
        if (frame !== null && picture !== null) setView(new Zoom(picture, frame).fit());
    }, [frame, picture]);

    /** Where an event happened, from the frame's centre. */
    const fromCentre = (event: MouseEvent): Point => {
        const box = stage.current!.getBoundingClientRect();
        return { x: event.clientX - box.left - box.width / 2, y: event.clientY - box.top - box.height / 2 };
    };
    const zoomBy = (factor: number, at?: Point) => {
        if (zoom !== null && view !== null) setView(zoom.zoomAt(view, factor, at));
    };

    const onKeyDown = (event: KeyboardEvent) => {
        if (event.key === "+" || event.key === "=") zoomBy(ZOOM_STEP);
        else if (event.key === "-") zoomBy(1 / ZOOM_STEP);
        else if (event.key === "0" && zoom !== null) setView(zoom.fit());
    };
    const onWheel = (event: WheelEvent) => {
        event.preventDefault();
        zoomBy(wheelFactor(event.deltaY, event.deltaMode), fromCentre(event));
    };
    const onPointerDown = (event: PointerEvent) => {
        if (event.button !== 0 || view === null) return;
        fingers.current.set(event.pointerId, fromCentre(event));
        if (fingers.current.size === 1) press.current = { press: new Press(fromCentre(event), event.target instanceof HTMLImageElement), from: view };
        else {
            press.current = null;
            pinch.current = fingers.current.size === 2 ? new Pinch(view, twoFingers()) : null;
        }
    };
    const onPointerMove = (event: PointerEvent) => {
        if (!fingers.current.has(event.pointerId) || zoom === null) return;
        fingers.current.set(event.pointerId, fromCentre(event));
        if (pinch.current !== null) setView(pinch.current.view(zoom, twoFingers()));
        if (press.current === null) return;
        const by = press.current.press.moveTo(fromCentre(event));
        if (by === null) return;
        // Held only once it is a drag, which follows the pointer off the frame: a click keeps its own target, which a double-click needs.
        if (!stage.current!.hasPointerCapture(event.pointerId)) stage.current!.setPointerCapture(event.pointerId);
        setDragging(true);
        setView(zoom.pan(press.current.from, by));
    };
    // A finger lifted ends a pinch, and the one left doesn't drag until it is lifted too.
    const onPointerUp = (event: PointerEvent) => {
        fingers.current.delete(event.pointerId);
        pinch.current = null;
        const closes = press.current?.press.closes ?? false;
        press.current = null;
        setDragging(false);
        if (closes) dialog.current!.close();
    };
    const twoFingers = (): [Point, Point] => {
        const [first, second] = fingers.current.values();
        return [first!, second!];
    };
    const onDoubleClick = (event: MouseEvent) => {
        if (zoom !== null && view !== null && event.target instanceof HTMLImageElement) setView(zoom.toggle(view, fromCentre(event)));
    };

    const zoomed = zoom !== null && view !== null && zoom.zoomed(view);
    const pictureClass = dragging ? "lightbox-picture lightbox-dragging" : zoomed ? "lightbox-picture lightbox-zoomed" : "lightbox-picture";
    return (
        <dialog ref={dialog} class="lightbox" aria-label={label} onKeyDown={onKeyDown}>
            <div ref={stage} class="lightbox-stage" onWheel={onWheel} onPointerDown={onPointerDown} onPointerMove={onPointerMove} onPointerUp={onPointerUp} onPointerCancel={onPointerUp} onDblClick={onDoubleClick}>
                <img
                    class={pictureClass}
                    src={src}
                    alt={label}
                    draggable={false}
                    style={picture === null || view === null ? { visibility: "hidden" } : placed(picture, view)}
                    onLoad={(event) => {
                        const image = event.currentTarget;
                        setPicture((shown) => shown?.width === image.naturalWidth && shown.height === image.naturalHeight ? shown : { width: image.naturalWidth, height: image.naturalHeight });
                    }}
                />
            </div>
            <div class="lightbox-tools">
                <Tool label={lightboxTools.zoomOut} disabled={!zoomed} onClick={() => zoomBy(1 / ZOOM_STEP)}>
                    <path d="M5 12h14" />
                </Tool>
                <button type="button" class="lightbox-scale" title={lightboxTools.fit} disabled={!zoomed} onClick={() => zoom !== null && setView(zoom.fit())}>
                    {view === null ? "" : `${Math.round(view.scale * 100)}%`}
                </button>
                <Tool label={lightboxTools.zoomIn} disabled={zoom === null || view === null || !zoom.canZoomIn(view)} onClick={() => zoomBy(ZOOM_STEP)}>
                    <path d="M5 12h14M12 5v14" />
                </Tool>
                <a class="lightbox-tool" href={src} target="_blank" rel="noreferrer" title={lightboxTools.newTab} aria-label={lightboxTools.newTab}>
                    <Icon>
                        <path d="M14 4h6v6M20 4l-9 9M18 14v5a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1V7a1 1 0 0 1 1-1h5" />
                    </Icon>
                </a>
                <Tool label={lightboxTools.close} autofocus onClick={() => dialog.current!.close()}>
                    <path d="M6 6l12 12M18 6L6 18" />
                </Tool>
            </div>
        </dialog>
    );
}

function sizeOf(element: HTMLElement): Size {
    return { width: element.clientWidth, height: element.clientHeight };
}

/** The picture's place in the frame: its size at the view's scale, its centre at the view's offset from the frame's. */
function placed(picture: Size, view: View) {
    return { width: `${picture.width * view.scale}px`, height: `${picture.height * view.scale}px`, transform: `translate(-50%, -50%) translate(${view.offset.x}px, ${view.offset.y}px)` };
}

function Tool({ label, disabled = false, autofocus = false, onClick, children }: { label: string; disabled?: boolean; autofocus?: boolean; onClick: () => void; children: ComponentChildren }) {
    return (
        <button type="button" class="lightbox-tool" title={label} aria-label={label} disabled={disabled} autofocus={autofocus} onClick={onClick}>
            <Icon>{children}</Icon>
        </button>
    );
}

function Icon({ children }: { children: ComponentChildren }) {
    return (
        <svg viewBox="0 0 24 24" width="20" height="20" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
            {children}
        </svg>
    );
}
