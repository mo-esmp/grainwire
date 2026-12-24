// ignore_for_file: public_member_api_docs, not part of the package's API

/// Outside a browser there are no tabs: every client gets a new id.
String tabId(String Function() create) => create();
