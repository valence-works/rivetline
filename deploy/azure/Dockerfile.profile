# Private web image only. The operator supplies a separate reviewed build context.
FROM cloud
COPY --from=profile / /opt/rivetline/profile/
ENV Cloud__ApplicationProfile=/opt/rivetline/profile
