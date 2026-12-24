import { defineConfig } from "vite";

// `npm run build` writes the page into the server's wwwroot, so `dotnet run` serves it.
// `npm run dev` serves it with hot reload and forwards /mqtt to the server on port 5500.
export default defineConfig({
  build: {
    outDir: "../Nightjar.Server/wwwroot",
    emptyOutDir: true,
    // Nearly all of it is Three.js, and the page can show nothing without it.
    chunkSizeWarningLimit: 1200,
  },
  server: {
    proxy: {
      "/mqtt": { target: "ws://localhost:5500", ws: true },
    },
  },
});
