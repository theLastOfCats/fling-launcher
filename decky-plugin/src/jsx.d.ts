// React 19 types removed the global JSX namespace; this project uses the
// classic runtime with the SP_REACT factory (see tsconfig jsxFactory), so
// restore the global IntrinsicElements alias for typechecking.
import type { JSX as ReactJSX } from "react";

declare global {
  namespace JSX {
    interface IntrinsicElements extends ReactJSX.IntrinsicElements {}
  }
}

export {};
