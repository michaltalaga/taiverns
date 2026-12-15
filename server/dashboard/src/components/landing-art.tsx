// The landing page's pictures, drawn inline so that the page loads nothing more: a tAIvern at night, how quests and loot
// go between quest givers and peons, and what a shared GPU is like without tAIverns and with it. Their motion is CSS
// (styles.css, "The landing page"), and SMIL for what moves along a path; a reader who asks for less motion gets none.

/** A peon, its feet at 0,0, facing left, with a GPU on its back whose fans spin. */
function Peon({ walking = false }: { walking?: boolean }) {
    return (
        <g class="peon">
            <ellipse cx="0" cy="0" rx="12" ry="3" fill="#000" opacity="0.3" />
            <rect class={walking ? "peon-leg peon-leg-a" : "peon-leg"} x="-6" y="-9" width="4" height="9" rx="2" fill="#2a1d14" />
            <rect class={walking ? "peon-leg peon-leg-b" : "peon-leg"} x="2" y="-9" width="4" height="9" rx="2" fill="#2a1d14" />
            <path d="M-10 -7 Q-12 -27 0 -30 Q12 -27 10 -7 Z" fill="#3d6b5e" />
            <rect x="5" y="-31" width="14" height="23" rx="2.5" fill="#2b2b33" stroke="#15151a" />
            <rect x="6.5" y="-29.5" width="1.6" height="20" rx="0.8" fill="#e7a34a" />
            <Fan cx={13} cy={-24.5} r={4.3} />
            <Fan cx={13} cy={-14} r={4.3} />
            <circle cx="-1" cy="-36" r="8" fill="#f0c49a" />
            <path d="M-9 -36 Q-9 -48 1 -47 Q11 -45 9 -33 Q6 -41 -1 -41 Q-6 -41 -9 -36 Z" fill="#2f5649" />
            <circle class="peon-eye" cx="-5" cy="-35.5" r="1.25" fill="#2a2018" />
            <circle cx="-3" cy="-32.5" r="1.7" fill="#e89a86" opacity="0.7" />
            <path d="M-8 -31.5 Q-6.5 -30 -5 -31" stroke="#2a2018" stroke-width="0.9" fill="none" stroke-linecap="round" />
            <g transform="rotate(-12 -15 -18)">
                <rect x="-19" y="-25" width="8" height="11" rx="1.5" fill="#f3e3c0" />
                <path d="M-17.5 -21.5h5M-17.5 -19h5M-17.5 -16.5h3" stroke="#b08a5a" stroke-width="0.8" />
            </g>
        </g>
    );
}

/** A GPU's fan, which spins. */
function Fan({ cx, cy, r }: { cx: number; cy: number; r: number }) {
    return (
        <g>
            <circle cx={cx} cy={cy} r={r} fill="#43434f" />
            <g class="fan-spin">
                <path d={`M${cx} ${cy}l${r * 0.15} ${-r * 0.85}a${r * 0.5} ${r * 0.5} 0 0 1 ${r * 0.55} ${r * 0.55}z`} fill="#9a9aa8" />
                <path d={`M${cx} ${cy}l${r * 0.66} ${r * 0.55}a${r * 0.5} ${r * 0.5} 0 0 1 ${-r * 0.75} ${r * 0.2}z`} fill="#9a9aa8" />
                <path d={`M${cx} ${cy}l${-r * 0.8} ${r * 0.3}a${r * 0.5} ${r * 0.5} 0 0 1 ${r * 0.2} ${-r * 0.75}z`} fill="#9a9aa8" />
            </g>
            <circle cx={cx} cy={cy} r={r * 0.22} fill="#2b2b33" />
        </g>
    );
}

/** The mug of the logo (public/favicon.svg), 32 units square. */
function Mug() {
    return (
        <g>
            <path d="M8 9h13v15a2 2 0 0 1-2 2h-9a2 2 0 0 1-2-2z" fill="#e7a34a" />
            <path d="M21 12h2.5a2.5 2.5 0 0 1 2.5 2.5v4a2.5 2.5 0 0 1-2.5 2.5H21" fill="none" stroke="#e7a34a" stroke-width="2.2" />
            <path d="M7 9.5c0-2.2 1.8-3.5 3.6-3 .8-1.4 3.4-1.9 4.9-.5 1.7-1 4.5-.3 4.9 1.9.2 1-.3 1.6-1.2 1.6H8.2c-.7 0-1.2 0-1.2 0z" fill="#fff4e2" />
            <path d="M12 13v9M16.5 13v9" stroke="#b86f1c" stroke-width="1.6" stroke-linecap="round" />
        </g>
    );
}

const stars: readonly (readonly [number, number, number])[] = [
    [40, 34, 1.4],
    [96, 70, 1],
    [150, 26, 1.6],
    [212, 58, 1],
    [268, 22, 1.3],
    [330, 48, 1],
    [384, 18, 1.5],
    [440, 44, 1],
    [470, 96, 1.2],
    [600, 30, 1.3],
    [616, 110, 1],
    [30, 120, 1.1],
    [560, 140, 0.9],
    [120, 150, 0.9],
];

const fireflies: readonly (readonly [number, number])[] = [
    [70, 318],
    [180, 300],
    [470, 312],
    [585, 296],
    [520, 330],
];

/** A tAIvern at night: its windows lit, smoke from its chimney, its sign swinging, a cat on its roof, and a peon coming in with its GPU. */
export function TavernScene() {
    return (
        <svg class="scene tavern-scene" viewBox="0 0 640 360" aria-hidden="true">
            <defs>
                <linearGradient id="tavern-sky" x1="0" y1="0" x2="0" y2="1">
                    <stop offset="0" stop-color="#141127" />
                    <stop offset="0.6" stop-color="#36264a" />
                    <stop offset="1" stop-color="#6e403a" />
                </linearGradient>
                <radialGradient id="tavern-glow">
                    <stop offset="0" stop-color="#ffcf73" stop-opacity="0.85" />
                    <stop offset="1" stop-color="#ffcf73" stop-opacity="0" />
                </radialGradient>
            </defs>
            <rect width="640" height="360" fill="url(#tavern-sky)" />
            {stars.map(([x, y, r], i) => <circle key={i} class="twinkle" style={{ animationDelay: `${(i * 0.37) % 3}s` }} cx={x} cy={y} r={r} fill="#fff7e0" />)}
            <circle cx="548" cy="72" r="27" fill="#f7e9c6" />
            <circle cx="538" cy="64" r="5" fill="#eadab0" />
            <circle cx="557" cy="84" r="3.5" fill="#eadab0" />
            <circle cx="556" cy="60" r="2.2" fill="#eadab0" />
            <path d="M0 268 Q120 222 240 254 T480 244 T640 248 V360 H0 Z" fill="#271d33" />
            <path d="M0 300 Q320 284 640 300 V360 H0 Z" fill="#2b2118" />
            <path d="M300 300 H322 Q330 330 352 360 H268 Q292 330 300 300 Z" fill="#46351f" />

            {/* The chimney and its smoke, behind the roof. */}
            <rect x="380" y="112" width="26" height="56" fill="#62554a" />
            <rect x="376" y="106" width="34" height="10" rx="2" fill="#4f443b" />
            <circle class="smoke" cx="393" cy="98" r="9" fill="#cfc4d6" />
            <circle class="smoke" style={{ animationDelay: "2s" }} cx="393" cy="98" r="9" fill="#cfc4d6" />
            <circle class="smoke" style={{ animationDelay: "4s" }} cx="393" cy="98" r="9" fill="#cfc4d6" />

            {/* The house. */}
            <rect x="190" y="180" width="240" height="122" fill="#5f3f26" />
            <path d="M190 232 H430" stroke="#3b2717" stroke-width="6" />
            <path d="M193 180 V302 M427 180 V302 M270 180 V232 M350 180 V232" stroke="#3b2717" stroke-width="6" />
            <path d="M193 232 L236 300 M427 232 L384 300" stroke="#3b2717" stroke-width="5" />
            <path d="M170 188 L310 104 L450 188 Z" fill="#7d3024" />
            <path d="M200 170 L310 104 L420 170 M226 156 L394 156 M252 140 L368 140" stroke="#5e2119" stroke-width="2" fill="none" />
            <path d="M166 190 L310 102 L454 190" stroke="#4a1a13" stroke-width="7" fill="none" stroke-linecap="round" />

            {/* Its windows and door, lit from within. */}
            <circle class="flicker" cx="236" cy="208" r="56" fill="url(#tavern-glow)" opacity="0.5" />
            <circle class="flicker" style={{ animationDelay: "0.7s" }} cx="384" cy="208" r="56" fill="url(#tavern-glow)" opacity="0.5" />
            <rect class="flicker" x="212" y="190" width="48" height="36" rx="3" fill="#ffc861" />
            <rect class="flicker" style={{ animationDelay: "0.7s" }} x="360" y="190" width="48" height="36" rx="3" fill="#ffc861" />
            <path d="M236 190 V226 M212 208 H260 M384 190 V226 M360 208 H408" stroke="#6a4321" stroke-width="3" />
            <rect x="208" y="186" width="56" height="44" rx="4" fill="none" stroke="#3b2717" stroke-width="4" />
            <rect x="356" y="186" width="56" height="44" rx="4" fill="none" stroke="#3b2717" stroke-width="4" />
            <circle class="flicker" style={{ animationDelay: "1.3s" }} cx="310" cy="150" r="13" fill="#ffc861" />
            <path d="M310 137 V163 M297 150 H323" stroke="#6a4321" stroke-width="2.5" />
            <circle cx="310" cy="150" r="14" fill="none" stroke="#3b2717" stroke-width="3.5" />
            <path d="M288 302 V262 A22 22 0 0 1 332 262 V302 Z" fill="#3a2414" />
            <path d="M299 246 V302 M310 240 V302 M321 246 V302" stroke="#2a190d" stroke-width="1.5" />
            <path class="flicker" d="M329 256 A22 22 0 0 0 326 250 L326 302 H332 V262 A22 22 0 0 0 329 256 Z" fill="#ffc861" opacity="0.8" />
            <circle cx="320" cy="276" r="2" fill="#c99a4a" />

            {/* A lantern by the door. */}
            <path d="M346 232 V240" stroke="#2a1c10" stroke-width="2" />
            <circle class="flicker" style={{ animationDelay: "0.4s" }} cx="346" cy="250" r="26" fill="url(#tavern-glow)" opacity="0.7" />
            <rect x="340" y="240" width="12" height="16" rx="3" fill="#ffd98a" stroke="#2a1c10" stroke-width="2" />

            {/* The sign, swinging. */}
            <path d="M430 198 H482" stroke="#2a1c10" stroke-width="4" stroke-linecap="round" />
            <g class="sign-swing">
                <path d="M440 198 V214 M472 198 V214" stroke="#2a1c10" stroke-width="1.5" />
                <rect x="428" y="212" width="56" height="42" rx="5" fill="#8a5a2b" stroke="#4a2f17" stroke-width="2.5" />
                <g transform="translate(440 216) scale(1.1)">
                    <Mug />
                </g>
            </g>

            {/* The quest board, its notes stirring, a quest waiting on it. */}
            <rect x="92" y="226" width="6" height="78" fill="#4a2f17" />
            <rect x="150" y="226" width="6" height="78" fill="#4a2f17" />
            <rect x="80" y="218" width="88" height="54" rx="3" fill="#7a5230" stroke="#4a2f17" stroke-width="3" />
            <g class="note-flutter">
                <rect x="88" y="226" width="22" height="26" rx="1.5" fill="#f3e3c0" transform="rotate(-5 99 226)" />
            </g>
            <g class="note-flutter" style={{ animationDelay: "0.8s" }}>
                <rect x="114" y="224" width="22" height="30" rx="1.5" fill="#efdcb4" transform="rotate(4 125 224)" />
                <circle cx="124" cy="248" r="3.2" fill="#b8382e" />
            </g>
            <g class="note-flutter" style={{ animationDelay: "1.5s" }}>
                <rect x="140" y="227" width="20" height="24" rx="1.5" fill="#f3e3c0" transform="rotate(-3 150 227)" />
            </g>
            <path d="M93 234 h14 M93 239 h12 M119 233 h12 M119 238 h12 M144 235 h12 M144 240 h9" stroke="#a88a5e" stroke-width="1.2" />
            <g class="bounce">
                <path d="M124 192 L124 206" stroke="#ffd25e" stroke-width="5" stroke-linecap="round" />
                <circle cx="124" cy="213" r="2.8" fill="#ffd25e" />
            </g>

            {/* The cat on the roof, its tail swishing, blinking now and then. */}
            <g>
                <path class="tail-swish" d="M257 136 Q270 132 268 118 Q267 112 263 114" stroke="#120e14" stroke-width="3.2" fill="none" stroke-linecap="round" />
                <ellipse cx="250" cy="133" rx="8" ry="10" fill="#120e14" />
                <circle cx="246" cy="121" r="6" fill="#120e14" />
                <path d="M241 118 L241.5 110 L246 115 Z M247 115 L251 110 L251.5 118 Z" fill="#120e14" />
                <g class="blink">
                    <ellipse cx="243.8" cy="120.5" rx="1.2" ry="1.4" fill="#ffd25e" />
                    <ellipse cx="248.4" cy="120.5" rx="1.2" ry="1.4" fill="#ffd25e" />
                </g>
            </g>

            {fireflies.map(([x, y], i) => <circle key={i} class="firefly" style={{ animationDelay: `${i * 1.1}s` }} cx={x} cy={y} r="1.8" fill="#ffe38a" />)}

            {/* A peon coming in with its GPU, whistling. */}
            <g transform="translate(350 310) scale(1.5)">
                <g class="peon-walk">
                    <g class="peon-bob">
                        <Peon walking />
                    </g>
                    <g class="whistle">
                        <ellipse cx="-6" cy="-56" rx="2.6" ry="2" fill="#ffd27a" />
                        <path d="M-3.6 -56 V-65 L0 -63" stroke="#ffd27a" stroke-width="1.3" fill="none" />
                    </g>
                </g>
            </g>
        </svg>
    );
}

/** A quest or a piece of loot, moving along one of QuestFlow's paths, named by its id. */
function Token({ path, dur, begin, kind }: { path: string; dur: number; begin: number; kind: "quest" | "loot" }) {
    return (
        <g class="moving" opacity="0">
            {kind === "quest"
                ? (
                    <g>
                        <rect x="-8" y="-6" width="16" height="12" rx="2" class="flow-token-quest" />
                        <path d="M-5 -2h10M-5 1.5h7" class="flow-token-lines" />
                    </g>
                )
                : (
                    <g>
                        <circle r="6" fill="#e9b949" stroke="#a8741a" stroke-width="1.5" />
                        <path d="M-1.5 -2.5h3M-1.5 2.5h3" stroke="#a8741a" stroke-width="1.2" />
                    </g>
                )}
            <animateMotion dur={`${dur}s`} begin={`${begin}s`} repeatCount="indefinite">
                <mpath href={`#${path}`} />
            </animateMotion>
            <animate attributeName="opacity" values="0;1;1;0" keyTimes="0;0.12;0.88;1" dur={`${dur}s`} begin={`${begin}s`} repeatCount="indefinite" />
        </g>
    );
}

const givers = [
    { title: "your app", detail: "in .NET or Node", icon: "code" },
    { title: "a coding agent", detail: "over MCP", icon: "agent" },
    { title: "a script", detail: "or a CI job, from a shell", icon: "terminal" },
] as const;

const peons = [
    { title: "your PC", detail: "a peon on CUDA" },
    { title: "a friend's PC", detail: "a peon on Vulkan" },
    { title: "a rented GPU", detail: "a peon, anywhere" },
] as const;

/** Where QuestFlow puts its parts: side by side on a wide screen, one above another on a phone. */
interface FlowLayout {
    readonly id: string;
    readonly width: number;
    readonly height: number;
    readonly box: number;
    readonly givers: readonly (readonly [number, number])[];
    readonly taivern: readonly [number, number];
    readonly peons: readonly (readonly [number, number])[];
    readonly posts: readonly string[];
    readonly claims: readonly string[];
    readonly loot: string;
    readonly labels: readonly { readonly text: string; readonly x: number; readonly y: number; readonly vertical?: boolean }[];
    readonly lootLabel: { readonly x: number; readonly y: number; readonly vertical: boolean };
}

const wide: FlowLayout = {
    id: "flow-wide",
    width: 760,
    height: 350,
    box: 176,
    givers: [[16, 40], [16, 135], [16, 230]],
    taivern: [290, 30],
    peons: [[568, 40], [568, 135], [568, 230]],
    posts: ["M192 70 C240 70 240 118 290 118", "M192 165 C240 165 240 165 290 165", "M192 260 C240 260 240 212 290 212"],
    claims: ["M470 118 C520 118 520 70 568 70", "M470 165 C520 165 520 165 568 165", "M470 212 C520 212 520 260 568 260"],
    loot: "M656 290 C656 330 104 330 104 290",
    labels: [
        { text: "post", x: 241, y: 157 },
        { text: "claim", x: 519, y: 157 },
    ],
    lootLabel: { x: 380, y: 343, vertical: false },
};

const tall: FlowLayout = {
    id: "flow-tall",
    width: 360,
    height: 780,
    box: 280,
    givers: [[10, 10], [10, 80], [10, 150]],
    taivern: [60, 255],
    peons: [[10, 570], [10, 640], [10, 710]],
    posts: ["M150 210 V255"],
    claims: ["M150 525 V570"],
    loot: "M290 740 C345 740 345 40 290 40",
    labels: [
        { text: "post", x: 162, y: 237 },
        { text: "claim", x: 162, y: 552 },
    ],
    lootLabel: { x: 344, y: 390, vertical: true },
};

/** How it works: quest givers post quests to a tAIvern, peons claim them, and the loot goes back to the quest givers, not through the server. */
export function QuestFlow({ tall: isTall = false }: { tall?: boolean }) {
    const layout = isTall ? tall : wide;
    const [tx, ty] = layout.taivern;
    return (
        <svg
            class={isTall ? "scene flow flow-tall" : "scene flow flow-wide"}
            viewBox={`0 0 ${layout.width} ${layout.height}`}
            role="img"
            aria-label="Quest givers post quests to a tAIvern; peons on machines with GPUs claim them; the loot goes back to the quest givers peer to peer, or through the tAIvern's store."
        >
            {layout.posts.map((d, i) => <path key={d} id={`${layout.id}-post-${i}`} d={d} class="flow-line" />)}
            {layout.claims.map((d, i) => <path key={d} id={`${layout.id}-claim-${i}`} d={d} class="flow-line" />)}
            <path id={`${layout.id}-loot`} d={layout.loot} class="flow-line flow-line-loot" />
            {layout.labels.map((label) => (
                <text key={label.text} x={label.x} y={label.y} class="flow-label" text-anchor={isTall ? "start" : "middle"}>
                    {label.text}
                </text>
            ))}
            <text
                x={layout.lootLabel.x}
                y={layout.lootLabel.y}
                class="flow-label"
                text-anchor="middle"
                transform={layout.lootLabel.vertical ? `rotate(90 ${layout.lootLabel.x} ${layout.lootLabel.y})` : undefined}
            >
                loot: peer to peer, or through your store
            </text>

            {givers.map((giver, i) => (
                <g key={giver.title} transform={`translate(${layout.givers[i]![0]} ${layout.givers[i]![1]})`}>
                    <rect width={layout.box} height="60" rx="12" class="flow-box" />
                    <g transform="translate(14 18)" class="flow-icon">
                        <FeatureIcon name={giver.icon} />
                    </g>
                    <text x="50" y="27" class="flow-title">{giver.title}</text>
                    <text x="50" y="45" class="flow-detail">{giver.detail}</text>
                </g>
            ))}

            <g transform={`translate(${tx} ${ty})`}>
                <rect width="180" height="270" rx="16" class="flow-taivern" />
                <g transform="translate(14 10) scale(0.9)">
                    <Mug />
                </g>
                <text x="48" y="30" class="flow-title">your tAIvern</text>
                <text x="14" y="54" class="flow-detail">a queue, with its models,</text>
                <text x="14" y="69" class="flow-detail">its keys and who joined it</text>
                {[86, 126, 166, 206].map((y, i) => (
                    <g key={y} transform={`translate(16 ${y})`}>
                        <rect width="148" height="30" rx="7" class="flow-quest" />
                        <circle cx="16" cy="15" r="5" class={i === 0 ? "flow-dot flow-dot-active" : "flow-dot"} />
                        <path d={`M30 11 h${70 - i * 9} M30 19 h${46 + i * 7}`} class="flow-quest-lines" />
                    </g>
                ))}
            </g>

            {peons.map((peon, i) => (
                <g key={peon.title} transform={`translate(${layout.peons[i]![0]} ${layout.peons[i]![1]})`}>
                    <rect width={layout.box} height="60" rx="12" class="flow-box" />
                    <rect x="10" y="17" width="34" height="26" rx="4" fill="#2b2b33" />
                    <rect x="12" y="19" width="2" height="22" rx="1" fill="#e7a34a" />
                    <Fan cx={22} cy={30} r={7} />
                    <Fan cx={36} cy={30} r={7} />
                    <text x="56" y="27" class="flow-title">{peon.title}</text>
                    <text x="56" y="45" class="flow-detail">{peon.detail}</text>
                </g>
            ))}

            {isTall
                ? [0, -1].map((begin) => <Token key={`post${begin}`} path={`${layout.id}-post-0`} dur={2} begin={begin} kind="quest" />)
                : layout.posts.map((d, i) => <Token key={d} path={`${layout.id}-post-${i}`} dur={3} begin={-i} kind="quest" />)}
            {isTall
                ? [-0.5, -1.5].map((begin) => <Token key={`claim${begin}`} path={`${layout.id}-claim-0`} dur={2} begin={begin} kind="quest" />)
                : layout.claims.map((d, i) => <Token key={d} path={`${layout.id}-claim-${i}`} dur={3} begin={-0.5 - i} kind="quest" />)}
            {[0, -1.6, -3.2].map((begin) => <Token key={begin} path={`${layout.id}-loot`} dur={4.8} begin={begin} kind="loot" />)}
        </svg>
    );
}

/** A project, as a little figure: its body's colour, and its feet at 0,0. */
function Project({ colour }: { colour: string }) {
    return (
        <g>
            <ellipse cx="0" cy="0" rx="11" ry="3" fill="#000" opacity="0.15" />
            <rect x="-11" y="-30" width="22" height="28" rx="9" fill={colour} />
            <circle cx="0" cy="-38" r="9" fill="#f0c49a" />
            <circle cx="-3" cy="-39" r="1.2" fill="#2a2018" />
            <circle cx="3" cy="-39" r="1.2" fill="#2a2018" />
        </g>
    );
}

/** Two projects in a tug of war over one GPU, which runs out of memory; then the same projects in line, and a peon running their quests one at a time. */
export function GpuBrawl() {
    return (
        <svg class="scene brawl" viewBox="0 0 700 240" role="img" aria-label="Without tAIverns, two projects pull at one GPU, and it runs out of memory. With tAIverns, the projects wait in line and one peon runs their quests one at a time.">
            <rect x="0" y="0" width="340" height="240" rx="16" class="flow-panel" />
            <rect x="360" y="0" width="340" height="240" rx="16" class="flow-panel" />
            <text x="20" y="32" class="flow-title">Without tAIverns</text>
            <text x="380" y="32" class="flow-title">With tAIverns</text>

            {/* The tug of war. */}
            <g class="tug">
                <path d="M78 170 Q120 160 150 152 M190 152 Q220 160 262 170" stroke="#a8741a" stroke-width="3" fill="none" />
                <g transform="translate(70 200) rotate(-10)">
                    <Project colour="#6cb4ee" />
                </g>
                <g transform="translate(270 200) rotate(10)">
                    <Project colour="#ef8a80" />
                </g>
                <g class="shake">
                    <rect x="135" y="134" width="70" height="34" rx="5" fill="#2b2b33" stroke="#15151a" />
                    <rect x="138" y="137" width="2.5" height="28" rx="1" fill="#e7a34a" />
                    <Fan cx={158} cy={151} r={11} />
                    <Fan cx={186} cy={151} r={11} />
                </g>
            </g>
            <g class="spark">
                <path d="M128 128 l-8 -8 M212 128 l8 -8 M170 124 v-10 M124 150 h-8 M216 150 h8" stroke="#ffd25e" stroke-width="2.5" stroke-linecap="round" />
            </g>
            <g class="oom">
                <path d="M110 58 L128 66 L136 52 L150 64 L166 48 L176 64 L196 52 L200 68 L226 62 L214 80 L232 92 L210 96 L214 112 L192 102 L180 116 L168 102 L148 114 L146 98 L120 104 L130 88 L108 80 Z" fill="#b8382e" />
                <text x="170" y="86" class="brawl-oom" text-anchor="middle">OUT OF</text>
                <text x="170" y="98" class="brawl-oom" text-anchor="middle">MEMORY</text>
            </g>
            <text x="70" y="226" class="flow-detail" text-anchor="middle">project A</text>
            <text x="270" y="226" class="flow-detail" text-anchor="middle">project B</text>

            {/* The line, and the peon at its GPU. */}
            <path d="M380 204 H680" class="flow-line" />
            {[
                [400, "#6cb4ee"],
                [436, "#ef8a80"],
                [472, "#6ccb88"],
            ].map(([x, colour], i) => (
                <g key={x} transform={`translate(${x} 204)`}>
                    <g class="wait" style={{ animationDelay: `${i * 0.4}s` }}>
                        <Project colour={colour as string} />
                        <rect x="6" y="-24" width="9" height="12" rx="1.5" fill="#f3e3c0" transform="rotate(12 10 -18)" />
                    </g>
                </g>
            ))}
            <path d="M494 170 h20 m-6 -6 l6 6 l-6 6" stroke="var(--muted)" stroke-width="2" fill="none" stroke-linecap="round" />
            <rect x="590" y="160" width="74" height="8" rx="2" fill="#7a5230" />
            <rect x="596" y="168" width="6" height="36" fill="#5a3b20" />
            <rect x="652" y="168" width="6" height="36" fill="#5a3b20" />
            <rect x="598" y="128" width="58" height="30" rx="5" fill="#2b2b33" stroke="#15151a" />
            <rect x="601" y="131" width="2.5" height="24" rx="1" fill="#e7a34a" />
            <Fan cx={618} cy={143} r={9.5} />
            <Fan cx={642} cy={143} r={9.5} />
            <g transform="translate(556 204)">
                <g class="peon-bob">
                    <g transform="scale(-1 1)">
                        <Peon />
                    </g>
                </g>
            </g>
            <g class="done">
                <circle cx="627" cy="104" r="12" fill="#237a3e" />
                <path d="M621 104 l4.5 4.5 l8 -9" stroke="#fff" stroke-width="2.6" fill="none" stroke-linecap="round" stroke-linejoin="round" />
            </g>
            <text x="440" y="226" class="flow-detail" text-anchor="middle">projects, in line</text>
            <text x="610" y="226" class="flow-detail" text-anchor="middle">one quest at a time</text>
        </svg>
    );
}

export type FeatureIconName = "code" | "agent" | "cloud" | "terminal" | "machines" | "share" | "hash" | "replay" | "lock";

/** A small line icon, 24 units square, drawn in the text's colour. */
export function FeatureIcon({ name }: { name: FeatureIconName }) {
    return (
        <svg class="feature-icon" viewBox="0 0 24 24" width="24" height="24" aria-hidden="true" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round">
            {name === "code" && <path d="M8 7 3 12l5 5M16 7l5 5-5 5M14 4l-4 16" />}
            {name === "agent" && (
                <>
                    <rect x="4" y="8" width="16" height="12" rx="3.5" />
                    <path d="M12 4.5V8M9 13.5v1M15 13.5v1M2 13v2M22 13v2" />
                    <circle cx="12" cy="3.5" r="1" />
                </>
            )}
            {name === "cloud" && <path d="M7 14.5a3.5 3.5 0 0 1-.4-7A5 5 0 0 1 16.3 8 3.3 3.3 0 0 1 17 14.5M12 11v9M9 17l3 3 3-3" />}
            {name === "terminal" && (
                <>
                    <rect x="3" y="4" width="18" height="16" rx="2.5" />
                    <path d="m7 9 3 3-3 3M12.5 15H17" />
                </>
            )}
            {name === "machines" && (
                <>
                    <rect x="2" y="4" width="9" height="7" rx="1.5" />
                    <rect x="13" y="4" width="9" height="7" rx="1.5" />
                    <rect x="7.5" y="14" width="9" height="7" rx="1.5" />
                </>
            )}
            {name === "share" && (
                <>
                    <circle cx="9" cy="8" r="3.2" />
                    <path d="M3 20a6 6 0 0 1 12 0" />
                    <circle cx="17.5" cy="9" r="2.5" />
                    <path d="M16.5 14.2A5 5 0 0 1 22 19.5" />
                </>
            )}
            {name === "hash" && <path d="M9.5 3 7.5 21M16.5 3l-2 18M4 8.5h17M3 15.5h17" />}
            {name === "replay" && <path d="M4.5 12a7.5 7.5 0 1 0 2.2-5.3L4 9.4M4 4v5.4h5.4" />}
            {name === "lock" && (
                <>
                    <rect x="4.5" y="10.5" width="15" height="10" rx="2.5" />
                    <path d="M8 10.5V7.5a4 4 0 0 1 8 0v3M12 14.5v2.5" />
                </>
            )}
        </svg>
    );
}
