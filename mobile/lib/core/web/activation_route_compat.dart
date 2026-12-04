const publicTokenPaths = {'/ativar', '/recuperar-acesso'};

Uri? publicTokenHashRouteForDirectUrl(Uri location) {
  if (!publicTokenPaths.contains(location.path)) return null;

  final route = Uri(
    path: location.path,
    query: location.hasQuery ? location.query : null,
  );
  return Uri(
    scheme: location.scheme,
    userInfo: location.userInfo.isEmpty ? null : location.userInfo,
    host: location.host,
    port: location.hasPort ? location.port : null,
    path: '/',
    fragment: route.toString(),
  );
}

Uri? publicTokenHashRouteWithoutToken(Uri location) {
  final route = Uri.tryParse(location.fragment);
  if (route == null ||
      !publicTokenPaths.contains(route.path) ||
      !route.hasQuery) {
    return null;
  }

  final query = Map<String, String>.from(route.queryParameters)
    ..remove('token');
  if (query.length == route.queryParameters.length) return null;

  final cleanRoute = route.replace(
    queryParameters: query.isEmpty ? <String, String>{} : query,
  );
  return location.replace(fragment: cleanRoute.toString());
}

Uri? activationHashRouteForDirectUrl(Uri location) => location.path == '/ativar'
    ? publicTokenHashRouteForDirectUrl(location)
    : null;

Uri? activationHashRouteWithoutToken(Uri location) =>
    Uri.tryParse(location.fragment)?.path == '/ativar'
    ? publicTokenHashRouteWithoutToken(location)
    : null;
