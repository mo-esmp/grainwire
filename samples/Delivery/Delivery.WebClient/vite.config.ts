import { defineConfig } from "vite";

// `npm run build` writes the site into the server's wwwroot, so `dotnet run` serves it.
// `npm run dev` serves it with hot reload and forwards /mqtt and /api to the server on port 5400.
export default defineConfig({
  build: {
    outDir: "../Delivery.Server/wwwroot",
    emptyOutDir: true,
    chunkSizeWarningLimit: 900,
  },
  server: {
    // The map is beside this folder, because the server reads it too.
    fs: { allow: [".."] },
    proxy: {
      "/mqtt": { target: "ws://localhost:5400", ws: true },
      "/api": { target: "http://localhost:5400" },
    },
  },
});
