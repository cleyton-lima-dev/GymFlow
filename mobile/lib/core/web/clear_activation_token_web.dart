import 'dart:js_interop';

import 'package:web/web.dart' as web;

import 'activation_route_compat.dart';

String? _pendingPath;
String? _pendingToken;
bool _listeningForRouteChanges = false;

void prepareDirectActivationRoute() {
  if (!_listeningForRouteChanges) {
    _listeningForRouteChanges = true;
    web.window.addEventListener(
      'hashchange',
      ((web.Event _) => _captureAndCleanPublicRoute()).toJS,
    );
    web.window.addEventListener(
      'popstate',
      ((web.Event _) => _captureAndCleanPublicRoute()).toJS,
    );
  }
  _captureAndCleanPublicRoute();
}

void _captureAndCleanPublicRoute() {
  final location = Uri.parse(web.window.location.href);
  final tokenLocation = publicTokenHashRouteForDirectUrl(location) ?? location;
  final route = Uri.tryParse(tokenLocation.fragment);
  if (route == null || !publicTokenPaths.contains(route.path)) {
    _pendingPath = null;
    _pendingToken = null;
    return;
  }

  // Keep only the token for this route, before the router can read or rewrite it.
  _pendingToken = route.queryParameters['token'];
  _pendingPath = _pendingToken == null ? null : route.path;
  final cleanLocation =
      publicTokenHashRouteWithoutToken(tokenLocation) ?? tokenLocation;
  if (cleanLocation != location) {
    web.window.history.replaceState(null, '', cleanLocation.toString());
  }
}

String captureActivationToken(String routeToken) {
  return _takeToken('/ativar', routeToken);
}

String captureRecoveryToken(String routeToken) {
  return _takeToken('/recuperar-acesso', routeToken);
}

String _takeToken(String path, String routeToken) {
  final pending = _pendingPath == path ? _pendingToken : null;
  _pendingPath = null;
  _pendingToken = null;
  return routeToken.isNotEmpty ? routeToken : pending ?? '';
}

void clearActivationTokenFromAddressBar() {
  final location = Uri.parse(web.window.location.href);
  final cleanLocation = activationHashRouteWithoutToken(location);
  if (cleanLocation == null) return;
  web.window.history.replaceState(null, '', cleanLocation.toString());
}

void clearRecoveryTokenFromAddressBar() {
  final location = Uri.parse(web.window.location.href);
  if (Uri.tryParse(location.fragment)?.path != '/recuperar-acesso') return;
  final cleanLocation = publicTokenHashRouteWithoutToken(location);
  if (cleanLocation == null) return;
  web.window.history.replaceState(null, '', cleanLocation.toString());
}
