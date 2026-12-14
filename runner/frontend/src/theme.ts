import { Button, createTheme, type CSSVariablesResolver, type MantineColorsTuple } from "@mantine/core";

const violet: MantineColorsTuple = [
  "#f3edff",
  "#e4d8fd",
  "#c4b5fd",
  "#c084fc",
  "#b56ef9",
  "#a855f7",
  "#7c3aed",
  "#6d28d9",
  "#4c1d95",
  "#2e1065",
];

const dark: MantineColorsTuple = [
  "#f5f3f8",
  "#c7c2d3",
  "#a79fb4",
  "#6f6a7d",
  "#3a3448",
  "#2a2536",
  "#1d1927",
  "#0b0b12",
  "#0b0b12",
  "#08080d",
];

const SANS = "Inter, -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, sans-serif";
const DISPLAY = "'Chakra Petch', ui-sans-serif, system-ui, sans-serif";
const MONO = "'JetBrains Mono Variable', ui-monospace, SFMono-Regular, Menlo, monospace";

export const theme = createTheme({
  primaryColor: "violet",
  primaryShade: 5,
  colors: { violet, dark },
  black: "#0b0b12",
  autoContrast: true,
  luminanceThreshold: 0.18,
  fontFamily: SANS,
  fontFamilyMonospace: MONO,
  headings: {
    fontFamily: DISPLAY,
    fontWeight: "700",
    sizes: {
      h1: { fontSize: "1.75rem", lineHeight: "1.15" },
      h2: { fontSize: "1.25rem", lineHeight: "1.25" },
      h3: { fontSize: "1rem", lineHeight: "1.35" },
      h4: { fontSize: "0.9375rem", lineHeight: "1.4" },
    },
  },
  defaultRadius: "xs",
  radius: { xs: "2px", sm: "2px", md: "2px", lg: "2px", xl: "2px" },
  cursorType: "pointer",
  focusRing: "auto",
  components: {
    Button: Button.extend({
      vars: (_theme, props) => ({
        root:
          !props.color && (props.variant ?? "filled") === "filled"
            ? { "--button-color": "var(--rb-on-accent)" }
            : {},
      }),
    }),
    Switch: { defaultProps: { size: "md" } },
    Tooltip: { defaultProps: { openDelay: 300, withArrow: true } },
  },
});

const shared = {
  "--mantine-color-body": "var(--rb-canvas)",
  "--mantine-color-text": "var(--rb-text)",
  "--mantine-color-dimmed": "var(--rb-text-muted)",
  "--mantine-color-anchor": "var(--rb-accent-text)",
  "--mantine-color-error": "var(--rb-bad)",
  "--mantine-color-placeholder": "var(--rb-text-faint)",
};

export const variables: CSSVariablesResolver = () => ({
  variables: {},
  light: {},
  dark: shared,
});
