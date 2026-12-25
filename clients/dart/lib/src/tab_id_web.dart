// ignore_for_file: public_member_api_docs, not part of the package's API

import 'dart:js_interop';

@JS('sessionStorage')
external _Storage? get _sessionStorage;

extension type _Storage(JSObject _) implements JSObject {
  external String? getItem(String key);
  external void setItem(String key, String value);
}

/// One id per browser tab, so that a page that is loaded again is recognised as the same tab.
String tabId(String Function() create) {
  const key = 'grainwire.clientId';
  try {
    final storage = _sessionStorage;
    final known = storage?.getItem(key);
    if (known != null && known.isNotEmpty) return known;
    final id = create();
    storage?.setItem(key, id);
    return id;
  } catch (_) {
    // The browser blocks the storage, or there is none (a worker).
    return create();
  }
}
