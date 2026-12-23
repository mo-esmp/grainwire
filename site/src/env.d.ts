declare namespace App {
  interface Locals {
    /** What Starlight knows about the docs page that is being drawn. Its package does not declare it. */
    starlightRoute: import("@astrojs/starlight/route-data").StarlightRouteData;
  }
}
