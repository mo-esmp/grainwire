# Rules for apps that are shrunk with R8 or ProGuard. The tools find this file by themselves. They are for the MQTT
# library behind the client (HiveMQ) and for Netty under it, which bring only some of what they need.

# Parts of other libraries that Netty and HiveMQ use when an app has them. This client does not add them.
-dontwarn com.aayushatharva.brotli4j.**
-dontwarn com.github.luben.zstd.**
-dontwarn com.google.protobuf.**
-dontwarn com.jcraft.jzlib.**
-dontwarn com.ning.compress.**
-dontwarn com.oracle.svm.core.annotate.**
-dontwarn io.netty.channel.epoll.**
-dontwarn io.netty.handler.proxy.**
-dontwarn io.netty.internal.tcnative.**
-dontwarn lzma.sdk.**
-dontwarn net.jpountz.**
-dontwarn org.apache.log4j.**
-dontwarn org.apache.logging.log4j.**
-dontwarn org.bouncycastle.**
-dontwarn org.conscrypt.**
-dontwarn org.eclipse.jetty.alpn.**
-dontwarn org.eclipse.jetty.npn.**
-dontwarn org.jboss.marshalling.**
-dontwarn org.slf4j.**
-dontwarn reactor.blockhound.**

# The queues of JCTools, of which Netty has a copy of its own, find their fields by name.
-keepclassmembers class org.jctools.** { volatile <fields>; }
-keepclassmembers class io.netty.util.internal.shaded.org.jctools.** { volatile <fields>; }

# Netty finds some of its own methods and fields by name.
-keepclassmembernames class io.netty.** { *; }

# Netty's handlers read from the generic types of their classes which messages they are for.
-keepattributes Signature
-keep,allowobfuscation,allowshrinking class * extends io.netty.channel.ChannelHandlerAdapter
