import { createRoot } from "react-dom/client";
import DesktopApp from "./DesktopApp";
import { connectDesktopHost } from "./desktop/bridge";
import "./desktop.css";

const mount = document.getElementById("root");
if (!mount) throw new Error("FolderLens desktop root is missing.");
createRoot(mount).render(<DesktopApp bridge={connectDesktopHost(window)} />);
