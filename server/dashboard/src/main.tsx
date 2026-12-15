import { render } from "preact";
import { App } from "./app";
import { Footer } from "./components/footer";
import "./styles.css";

render(
    <>
        <App />
        <Footer />
    </>,
    document.getElementById("app")!,
);
