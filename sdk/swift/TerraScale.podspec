Pod::Spec.new do |spec|
  spec.name = 'TerraScale'
  spec.version = '0.1.0'
  spec.summary = 'Async Swift SDK for the TerraScale HTTP API.'
  spec.description = 'Typed async/await Swift client for TerraScale documents, queries, and dynamic user token authentication.'
  spec.homepage = 'https://terrascale.tech'
  spec.license = { :type => 'MIT' }
  spec.author = { 'TerraScale' => 'support@terrascale.tech' }
  spec.source = { :git => 'https://github.com/TerraScale/terrascale.git', :tag => spec.version.to_s }
  spec.swift_version = '5.9'
  spec.ios.deployment_target = '15.0'
  spec.osx.deployment_target = '12.0'
  spec.tvos.deployment_target = '15.0'
  spec.watchos.deployment_target = '8.0'
  spec.source_files = 'Sources/TerraScale/**/*.swift'
  spec.frameworks = 'Foundation'
end
